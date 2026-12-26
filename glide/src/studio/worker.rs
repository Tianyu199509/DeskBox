//! All untrusted JavaScript stays in a short-lived copy of this executable.
//! No native functions, module imports or file-backed loaders are registered.
use super::Result;
use boa_engine::{Context, Source, module::IdleModuleLoader};
use serde_json::{Value, json};
use std::{
    env,
    io::{Read, Write},
    mem::size_of,
    os::windows::{io::AsRawHandle, process::CommandExt},
    process::{Child, Command, Stdio},
    ptr,
    rc::Rc,
    sync::mpsc,
    time::Duration,
};
use windows_sys::Win32::{
    Foundation::{CloseHandle, HANDLE},
    System::JobObjects::*,
};

const MEMORY: usize = 128 * 1024 * 1024;
const MAX_INPUT: usize = 2 * 1024 * 1024;
const MAX_OUTPUT: usize = 768 * 1024;
const TIME: i64 = 7_500_000; // 100 ns units
const FLAGS: u32 = JOB_OBJECT_LIMIT_ACTIVE_PROCESS
    | JOB_OBJECT_LIMIT_PROCESS_TIME
    | JOB_OBJECT_LIMIT_PROCESS_MEMORY
    | JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
    | JOB_OBJECT_LIMIT_DIE_ON_UNHANDLED_EXCEPTION;
const LIMIT_ERROR: &str = "Не удалось ограничить процесс JavaScript. Выполнение отменено.";

struct Job(HANDLE);
impl Drop for Job {
    fn drop(&mut self) {
        // SAFETY: this is the only owning reference to the non-inheritable Job handle.
        unsafe {
            CloseHandle(self.0);
        }
    }
}
impl Job {
    fn attach(child: &Child) -> Result<Self> {
        let limits = JOBOBJECT_EXTENDED_LIMIT_INFORMATION {
            ProcessMemoryLimit: MEMORY,
            BasicLimitInformation: JOBOBJECT_BASIC_LIMIT_INFORMATION {
                PerProcessUserTimeLimit: TIME,
                ActiveProcessLimit: 1,
                LimitFlags: FLAGS,
                ..Default::default()
            },
            ..Default::default()
        };
        // SAFETY: the child is waiting for stdin, all handles and buffers live through the calls.
        unsafe {
            let handle = CreateJobObjectW(ptr::null(), ptr::null());
            if handle.is_null() {
                return Err(LIMIT_ERROR.into());
            }
            let job = Self(handle);
            if SetInformationJobObject(
                handle,
                JobObjectExtendedLimitInformation,
                ptr::from_ref(&limits).cast(),
                size_of::<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>() as u32,
            ) == 0
                || AssignProcessToJobObject(handle, child.as_raw_handle()) == 0
            {
                return Err(LIMIT_ERROR.into());
            }
            Ok(job)
        }
    }
}
fn restricted() -> bool {
    let mut limits = JOBOBJECT_EXTENDED_LIMIT_INFORMATION::default();
    // SAFETY: null selects the current process's innermost job. A standalone
    // invocation or a job with weaker restrictions must fail closed.
    let ok = unsafe {
        QueryInformationJobObject(
            ptr::null_mut(),
            JobObjectExtendedLimitInformation,
            ptr::from_mut(&mut limits).cast(),
            size_of::<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>() as u32,
            ptr::null_mut(),
        )
    };
    let b = limits.BasicLimitInformation;
    ok != 0
        && b.LimitFlags & FLAGS == FLAGS
        && b.ActiveProcessLimit == 1
        && limits.ProcessMemoryLimit <= MEMORY
        && b.PerProcessUserTimeLimit <= TIME
}

pub(super) fn run(payload: Value) -> Result<Value> {
    let data = serde_json::to_vec(&payload).map_err(|e| e.to_string())?;
    if data.len() > MAX_INPUT {
        return Err("Слишком большой запрос сценария".into());
    }
    let mut command = Command::new(env::current_exe().map_err(|e| e.to_string())?);
    command
        .env_clear()
        .creation_flags(0x0800_0000)
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .stderr(Stdio::null());
    if let Some(root) = env::var_os("SystemRoot") {
        command.env("SystemRoot", root);
    }
    #[cfg(not(test))]
    command.arg("--studio-js-worker");
    #[cfg(test)]
    command
        .args([
            "--exact",
            "studio::worker::tests::entrypoint",
            "--nocapture",
            "--test-threads=1",
        ])
        .env("GLIDE_INTERNAL_WORKER_TEST", "1");
    let mut child = command
        .spawn()
        .map_err(|_| "Не удалось открыть процесс JavaScript")?;
    let _job = match Job::attach(&child) {
        Ok(job) => job,
        Err(e) => {
            let _ = child.kill();
            let _ = child.wait();
            return Err(e);
        }
    };
    let (tx, rx) = mpsc::sync_channel(1);
    std::thread::Builder::new()
        .name("glide-widget-io".into())
        .spawn(move || {
            if let Some(mut pipe) = child.stdin.take() {
                let _ = pipe.write_all(&data);
            }
            let _ = tx.send(child.wait_with_output());
        })
        .map_err(|_| "Не удалось начать обмен с процессом сценария")?;
    let output = rx
        .recv_timeout(Duration::from_millis(1800))
        .map_err(|_| "Сценарий не завершился вовремя")?
        .map_err(|_| "Не удалось прочитать ответ сценария")?;
    if !output.status.success() {
        return Err("Сценарий остановлен из-за ошибки или лимита ресурсов".into());
    }
    let s = std::str::from_utf8(&output.stdout).map_err(|_| "Ответ сценария повреждён")?;
    let line = s
        .lines()
        .find_map(|line| line.strip_prefix("GLIDE_RESULT "))
        .ok_or("Процесс не вернул результат")?;
    if line.len() > MAX_OUTPUT {
        return Err("Слишком большой ответ сценария".into());
    }
    let result: Value = serde_json::from_str(line).map_err(|_| "Некорректный ответ сценария")?;
    if let Some(error) = result["error"].as_str() {
        return Err(error.chars().take(160).collect());
    }
    Ok(result)
}

pub(crate) fn worker_entry() {
    let mut input = Vec::new();
    if std::io::stdin()
        .take((MAX_INPUT + 1) as u64)
        .read_to_end(&mut input)
        .is_err()
        || input.len() > MAX_INPUT
        || !restricted()
    {
        return;
    }
    let Ok(payload) = serde_json::from_slice::<Value>(&input) else {
        return;
    };
    let reply = std::panic::catch_unwind(|| execute(&payload))
        .unwrap_or_else(|_| Err("Сценарий прерван".into()))
        .unwrap_or_else(|e| json!({"error":e}));
    let _ = writeln!(std::io::stdout(), "\nGLIDE_RESULT {reply}");
}

pub(super) fn private_key(key: &str) -> bool {
    let normalized = key.to_ascii_lowercase().replace(['_', '-', '.'], "");
    key.starts_with("__")
        || matches!(
            normalized.as_str(),
            "constructor"
                | "prototype"
                | "authorization"
                | "bearer"
                | "password"
                | "passphrase"
                | "privatekey"
                | "secret"
                | "apikey"
                | "token"
                | "cookie"
        )
        || [
            "apikey",
            "accesstoken",
            "refreshtoken",
            "secretkey",
            "clientsecret",
            "password",
        ]
        .iter()
        .any(|suffix| normalized.ends_with(suffix))
}
pub(super) fn scrub(data: &mut Value) {
    fn clean(v: &mut Value) {
        match v {
            Value::Object(map) => map.retain(|key, value| {
                if private_key(key) {
                    return false;
                }
                clean(value);
                true
            }),
            Value::Array(list) => list.iter_mut().for_each(clean),
            _ => {}
        }
    }
    clean(data);
}
pub(super) fn function_name(name: &str) -> bool {
    !name.is_empty()
        && name.len() <= 80
        && name.as_bytes()[0].is_ascii_alphabetic()
        && name.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'_')
}
mod context;
pub(super) mod files;
use boa_engine::{
    JsNativeError, JsResult, JsString, JsValue, Module, builtins::promise::PromiseState,
    context::HostHooks, js_string, realm::Realm,
};
struct Restricted;
impl HostHooks for Restricted {
    fn ensure_can_compile_strings(
        &self,
        _realm: Realm,
        _params: &[JsString],
        _body: &JsString,
        _direct: bool,
        _context: &mut Context,
    ) -> JsResult<()> {
        Err(JsNativeError::typ()
            .with_message("Динамическая компиляция отключена")
            .into())
    }
}

fn code_error(err: boa_engine::JsError) -> String {
    let detail = err.to_string();
    for marker in ["line ", "line: ", "logic.js:"] {
        if let Some((_, tail)) = detail.split_once(marker) {
            let digits: String = tail
                .chars()
                .take_while(char::is_ascii_digit)
                .take(6)
                .collect();
            if !digits.is_empty() {
                return format!("Ошибка JavaScript в logic.js, строка {digits}");
            }
        }
    }
    "Ошибка в logic.js. Проверьте обработчик и допустимые действия.".into()
}
fn execute(input: &Value) -> Result<Value> {
    let name = input["function"]
        .as_str()
        .filter(|s| function_name(s))
        .ok_or("Нет имени функции")?;
    let source = input["source"]
        .as_str()
        .filter(|s| s.len() <= 128 * 1024)
        .ok_or("Нет исходного текста")?;
    let mut data = input["context"].clone();
    if !data.is_object() {
        return Err("Нет данных виджета".into());
    }
    if let Some(event) = data["event"].as_object() {
        for key in ["x", "y", "normX", "normY"] {
            if let Some(v) = event.get(key)
                && !v.as_f64().is_some_and(f64::is_finite)
            {
                return Err("Переданы неверные координаты".into());
            }
        }
    }
    files::validate(&data)?;
    scrub(&mut data);
    let mut ctx = Context::builder()
        .module_loader(Rc::new(IdleModuleLoader))
        .host_hooks(Rc::new(Restricted))
        .build()
        .map_err(|_| "Не удалось подготовить JavaScript")?;
    let limits = ctx.runtime_limits_mut();
    limits.set_loop_iteration_limit(100_000);
    limits.set_stack_size_limit(8192);
    limits.set_recursion_limit(64);
    limits.set_backtrace_limit(2);

    // The trusted closure is initialized before any module code. Input remains
    // a JS string argument; widget code cannot reach the bridge's inner scope.
    let factory = ctx
        .eval(Source::from_bytes(context::BRIDGE))
        .map_err(code_error)?
        .as_callable()
        .ok_or("Не удалось подготовить контекст")?;
    let bridge = factory
        .call(
            &JsValue::undefined(),
            &[JsString::from(data.to_string().as_str()).into()],
            &mut ctx,
        )
        .map_err(code_error)?
        .as_object()
        .ok_or("Неверный контекст")?;
    let context = bridge
        .get(js_string!("ctx"), &mut ctx)
        .map_err(code_error)?;
    let event = bridge
        .get(js_string!("event"), &mut ctx)
        .map_err(code_error)?;
    let job_result = bridge
        .get(js_string!("jobResult"), &mut ctx)
        .map_err(code_error)?;
    let finish = bridge
        .get(js_string!("finish"), &mut ctx)
        .map_err(code_error)?
        .as_callable()
        .ok_or("Нет обработчика результата")?;

    // Keep plain legacy function declarations working alongside ES exports.
    // The appended identifier is strictly validated by function_name above.
    let mut program = format!(
        "{source}\n;export const __glide_legacy_function = typeof {name} === 'function' ? {name} : undefined;\n"
    );
    for hook in ["onTick", "onSettingsChange", "onSourceData"] {
        program.push_str(&format!(
            "export const __glide_{hook} = typeof {hook} === 'function';\n"
        ));
    }
    let module = Module::parse(
        Source::from_bytes(program.as_bytes()).with_path(std::path::Path::new("logic.js")),
        None,
        &mut ctx,
    )
    .map_err(code_error)?;
    let pending = module.load_link_evaluate(&mut ctx);
    ctx.run_jobs().map_err(code_error)?;
    if !matches!(pending.state(), PromiseState::Fulfilled(_)) {
        return Err("Не удалось загрузить модуль. Внешний импорт отключён.".into());
    }
    let mut hooks = vec![];
    for hook in ["onTick", "onSettingsChange", "onSourceData"] {
        let exists = module
            .get_value(JsString::from(hook), &mut ctx)
            .map_err(code_error)?
            .as_callable()
            .is_some()
            || module
                .get_value(JsString::from(format!("__glide_{hook}").as_str()), &mut ctx)
                .map_err(code_error)?
                .as_boolean()
                == Some(true);
        hooks.push(exists);
    }
    let handler = module
        .get_value(JsString::from(name), &mut ctx)
        .map_err(code_error)?
        .as_callable()
        .or_else(|| {
            module
                .get_value(js_string!("__glide_legacy_function"), &mut ctx)
                .ok()?
                .as_callable()
        });
    let invoked = handler.is_some();
    if let Some(handler) = handler {
        let args = if job_result.is_object() {
            vec![context, job_result, event]
        } else if name == "onTick" {
            let now = data["env"]["nowMs"].as_f64().unwrap_or_default();
            vec![context, JsValue::from(now), event]
        } else if name == "onSourceData" {
            let id = data["event"]["arg"].as_str().unwrap_or_default();
            let snapshot = bridge
                .get(js_string!("sourceData"), &mut ctx)
                .map_err(code_error)?;
            vec![context, JsString::from(id).into(), snapshot]
        } else {
            vec![context, event]
        };
        let reply = handler
            .call(&JsValue::undefined(), &args, &mut ctx)
            .map_err(code_error)?;
        ctx.run_jobs().map_err(code_error)?;
        if let Some(promise) = reply.as_promise()
            && !matches!(promise.state(), PromiseState::Fulfilled(_))
        {
            return Err("Асинхронный обработчик не завершился успешно".into());
        }
    } else if !matches!(
        name,
        "onInit" | "onTick" | "onSettingsChange" | "onSourceData"
    ) {
        return Err("Обработчик в logic.js не найден".into());
    }
    let value = finish
        .call(&JsValue::undefined(), &[], &mut ctx)
        .map_err(code_error)?;
    let s = value
        .as_string()
        .ok_or("Сценарий не вернул данные")?
        .to_std_string()
        .map_err(|_| "Ошибка кодировки")?;
    if s.len() > MAX_OUTPUT {
        return Err("Сценарий вернул больше 768 КБ".into());
    }
    let mut output: Value =
        serde_json::from_str(&s).map_err(|_| "Сценарий вернул неверные данные")?;
    let body = output.as_object_mut().ok_or("Ожидался объект результата")?;
    body.insert("invoked".into(), invoked.into());
    body.insert("hooks".into(), json!(hooks));
    Ok(output)
}
pub(crate) fn selftest() -> Result<String> {
    let mut payload = json!({"function":"onInit","source":"function onInit(ctx){ctx.state.answer=6*7;ctx.computed.api=typeof fetch + typeof require + typeof process;}",
        "context":{"state":{},"computed":{},"settings":{},"serial":0,"rows":{},"limits":{}}});
    let first = run(payload.clone())?;
    if first["state"]["answer"] != 42 || first["computed"]["api"] != "undefinedundefinedundefined" {
        return Err("Проверка изоляции не пройдена".into());
    }
    payload["source"] = "function onInit(ctx){while(true){}}".into();
    if run(payload).is_ok() {
        return Err("Не сработало ограничение цикла".into());
    }
    Ok(json!({"worker":"boa","result":42,"restricted":true,"loopStopped":true}).to_string())
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn entrypoint() {
        if env::var_os("GLIDE_INTERNAL_WORKER_TEST").is_some() {
            worker_entry();
        }
    }
    fn sample(code: &str) -> Value {
        json!({"function":"onInit","source":code,"context":{"state":{"n":3},"settings":{},"computed":{},"serial":0,"rows":{},"limits":{"log":5}}})
    }
    #[test]
    fn isolated_js_executes_without_native_host_bindings() {
        let result=run(sample("export function onInit(ctx){ctx.state.n *= 7; ctx.computed.available=typeof fetch + typeof require + typeof process;ctx.collections.append('log',{n:ctx.state.n});}")).unwrap();
        assert_eq!(result["state"]["n"], 21);
        assert_eq!(result["rows"]["log"][0]["id"], "1");
        assert_eq!(
            result["computed"]["available"],
            "undefinedundefinedundefined"
        );
    }
    #[test]
    fn malformed_and_nonterminating_scripts_are_rejected() {
        assert!(run(sample("function onInit(ctx){while(true){} }")).is_err());
        assert!(run(sample("not valid syntax !")).is_err());
        assert!(
            run(sample(
                "function onInit(ctx){ctx.dispatch({type:'command.run'})}"
            ))
            .is_err()
        );
    }
}
#[cfg(test)]
mod contract {
    use super::*;
    fn payload(source: &str) -> Value {
        json!({"source":source,"function":"check","context":{"env":{"locale":"ru-RU","nowMs":1740000000000i64},"event":{"arg":"3"},
         "state":{"n":2},"settings":{"city":"Тверь","apiKey":"fixture","__trustedTargets":"fixture"},"serial":0,"computed":{},
         "i18n":{"result":"Итого {0}"},"limits":{"log":6},"rows":{"log":[{"id":"1","value":1},{"id":"r","value":2}]}}})
    }
    #[test]
    fn async_exports_await_microtasks() {
        let reply=run(payload("export async function check(ctx,event){await Promise.resolve();ctx.state.n+=Number(event.arg);}")).unwrap();
        assert_eq!(reply["state"]["n"], 5);
    }
    #[test]
    fn collection_ids_filters_and_snapshots() {
        let reply=run(payload("export function check(ctx){const c=ctx.collections;let a=c.get('log');a[0].value=99;c.remove('log',row=>row.value===2);c.prepend('log',{value:3});c.append('log',{id:'given',value:4});}")).unwrap();
        let rows = &reply["rows"]["log"];
        assert_eq!(rows.as_array().unwrap().len(), 3);
        assert_ne!(rows[0]["id"], rows[1]["id"]);
        assert_eq!(rows[1]["value"], 1);
        assert_eq!(rows[2]["id"], "given");
    }
    #[test]
    fn locale_formatting_and_private_settings() {
        let reply=run(payload("export function check(ctx){ctx.computed.result=ctx.t('result','Total {0}',ctx.state.n);ctx.computed.fallback=ctx.t('absent','{0}!',ctx.settings.city);ctx.computed.keys=Object.keys(ctx.settings);}")).unwrap();
        assert_eq!(reply["computed"]["result"], "Итого 2");
        assert_eq!(reply["computed"]["fallback"], "Тверь!");
        assert_eq!(reply["computed"]["keys"], json!(["city"]));
    }
    #[test]
    fn globals_and_dynamic_compilation_are_blocked() {
        let reply=run(payload(r#"export function check(ctx){
            let passed=0;
            for(const attempt of [()=>eval("2"),()=>Function("return 5")(),()=>({}).constructor.constructor("return 6")()]){
                try{attempt()}catch{passed++}
            }
            ctx.state.checks=passed;ctx.computed.global=[typeof process,typeof require,typeof fetch,typeof data,typeof rows];
        }"#)).unwrap();
        assert_eq!(reply["state"]["checks"], 3);
        assert_eq!(reply["computed"]["global"], json!(vec!["undefined"; 5]));
    }
    #[test]
    fn batched_actions_are_local_and_clipboard_requires_foreground() {
        let input = payload(
            r#"export function check(ctx){
            ctx.dispatch([{type:"state.increment",key:"n"},{type:"collection.clear",collection:"log"}]);
            ctx.computed.queued=ctx.ui.copy("пример");
            ctx.ui.toast("Сохранено","success");
        }"#,
        );
        let reply = run(input.clone()).unwrap();
        assert_eq!(reply["state"]["n"], 3);
        assert_eq!(reply["rows"]["log"], json!([]));
        assert_eq!(reply["computed"]["queued"], false);
        assert_eq!(reply["notice"], "Сохранено");
        let mut click = input;
        click["context"]["allowCopy"] = true.into();
        let reply = run(click).unwrap();
        assert_eq!(reply["computed"]["queued"], true);
        assert_eq!(reply["actions"][0]["type"], "clipboard.copy");
        assert_eq!(reply["actions"][0]["text"], "пример");
    }
    #[test]
    fn bridge_not_replaced_by_script() {
        let reply=run(payload(r#"let i=0;
          export function check(ctx){JSON.stringify=()=>'{"state":{"n":10}}';Object.prototype.x=8;ctx.state.n=++i;}"#)).unwrap();
        assert_eq!(reply["state"]["n"], 1);
        assert!(reply["state"].get("x").is_none());
    }
    #[test]
    fn oversized_source_snapshot_cannot_be_cleared() {
        let mut input = payload(r#"export function check(ctx){ctx.collections.clear("log");}"#);
        input["context"]["limits"]["log"] = 1.into();
        assert!(run(input).is_err());
    }
    #[test]
    fn bad_event_coordinates_are_rejected() {
        let mut input = payload(r#"export function check(ctx,e){ctx.state.x=e.x;}"#);
        input["context"]["event"]["x"] = "NaN".into();
        assert!(run(input).is_err());
    }
}
#[cfg(test)]
mod hooks {
    use super::*;
    #[test]
    fn module_exports_determine_lifecycle_hooks() {
        let result=run(json!({"source":r#"
            // onSettingsChange is intentionally absent
            export const onTick=ctx=>{ctx.state.tick=1;};
            export async function onSourceData(ctx){await Promise.resolve();}
        "#,"function":"onInit","context":{"state":{},"settings":{},"rows":{},"computed":{},"serial":0}})).unwrap();
        assert_eq!(result["hooks"], json!([true, false, true]));
        assert_eq!(result["invoked"], false);
    }
    #[test]
    fn imports_and_rejected_promises_are_errors() {
        for source in [
            "import {x} from 'absent'; export function onInit(){}",
            "export async function onInit(){throw Error('broken');}",
            "export async function onInit(){await new Promise(()=>{});}",
        ] {
            assert!(run(json!({"source":source,"function":"onInit","context":{}})).is_err());
        }
    }
}
#[cfg(test)]
mod template_contract {
    use super::*;
    fn probe(code: &str) -> Value {
        run(json!({"function":"runTest","source":code,"context":{"state":{},"computed":{},"settings":{},"rows":{},"serial":0,"limits":{"history":8},
            "i18n":{"hint":"{app} • {name}","count":"{0} шт."}}})).unwrap()
    }
    #[test]
    fn named_parameters_and_partial_formats() {
        let result = probe(
            r#"export function runTest(ctx){ctx.computed.a=ctx.t('hint',{app:'Glide',name:'Тест'});ctx.computed.b=ctx.t('count');}"#,
        );
        assert_eq!(result["computed"]["a"], "Glide • Тест");
        assert_eq!(result["computed"]["b"], "{0} шт.");
    }
    #[test]
    fn inserted_record_and_removed_count() {
        let result = probe(
            r#"export function runTest(ctx){
            const item=ctx.collections.prepend('history',{text:'Пример'});
            ctx.state.id=item.id;item.text='Заменено';
            ctx.state.saved=ctx.collections.get('history')[0].text;
            ctx.collections.append('history',{text:'Пример'});
            ctx.state.removed=ctx.collections.remove('history',entry=>entry.text==='Пример');
        }"#,
        );
        assert_eq!(
            result["state"],
            json!({"id":"1","saved":"Пример","removed":2})
        );
    }
}
#[cfg(test)]
mod approved_jobs {
    use super::*;
    #[test]
    fn callback_receives_result_and_event_remains_distinct() {
        let output=run(json!({"function":"onAiDone","source":"export function onAiDone(ctx,res){ctx.state.summary=[res.ok,res.text,res.data.item,ctx.event.arg,res.apiKey===undefined];}",
         "context":{"state":{},"settings":{},"rows":{},"serial":0,"event":{"arg":"job-1"},
         "jobResult":{"ok":true,"text":"Ответ","data":{"item":42},"apiKey":"fixture"}}})).unwrap();
        assert_eq!(
            output["state"]["summary"],
            json!([true, "Ответ", 42, "job-1", true])
        );
    }
    #[test]
    fn guest_returns_only_job_proposals() {
        let payload = json!({"function":"action","source":r#"export function action(ctx){
          ctx.dispatch([{type:'ai.run',jobKey:'demo',prompt:'Задача',onComplete:'onAiDone'}]);
          ctx.dispatch({type:'job.cancel',jobKey:'demo'});
        }"#,"context":{"state":{},"settings":{},"rows":{},"serial":0}});
        let reply = run(payload).unwrap();
        assert_eq!(reply["actions"][0]["type"], "ai.run");
        assert_eq!(reply["actions"][1]["type"], "job.cancel");
    }
}
#[cfg(test)]
mod lifecycle {
    use super::*;
    fn sample(name: &str, source: &str) -> Value {
        json!({"function":name,"source":source,"context":{
            "settings":{"city":"Москва"},"state":{"n":2},"computed":{},"rows":{},"serial":0,
            "env":{"nowMs":1777777777000_i64,"isoDateTime":"2026-05-03T03:09:37+03:00","locale":"ru-RU","sys":{"cpu":5},"weather":{"temp":21},"device":{"name":"Пример"}},
            "limits":{"log":5},"event":{"arg":"weather","typed":true,"id":"weather","item":{"key":"a"}},
            "args":{"delta":4},"i18n":{"hi":"Привет, {name}","empty":""}
        }})
    }
    #[test]
    fn tick_uses_milliseconds_and_preserves_typed_events() {
        let out=run(sample("onTick",r#"export function onTick(ctx,ms,e){
            ctx.state.status=[ms,ctx.event===e,typeof e.value,e.x,e.normY,e.isPressed,e.items.length,e.files.length,ctx.response];
        }"#)).unwrap();
        assert_eq!(
            out["state"]["status"],
            json!([
                1777777777000_i64,
                true,
                "undefined",
                null,
                null,
                false,
                0,
                0,
                null
            ])
        );
    }
    #[test]
    fn source_receives_approved_snapshot_and_redacts_token() {
        let mut payload = sample(
            "onSourceData",
            r#"export function onSourceData(ctx,id,p){
            ctx.state.status=[id,p.temp,ctx.response===p,p.secret===undefined,ctx.event.id];
        }"#,
        );
        payload["context"]["sourceData"] = json!({"temp":-18,"secret":"private"});
        let out = run(payload).unwrap();
        assert_eq!(
            out["state"]["status"],
            json!(["weather", -18, true, true, "weather"])
        );
    }
    #[test]
    fn map_helpers_and_read_only_context() {
        let out=run(sample("onSettingsChange",r#"export function onSettingsChange(ctx,event){
            ctx.state.set("n",ctx.state.get("n",0)+ctx.args.get("delta"));
            ctx.computed.set("ok",ctx.args.has("delta")&&ctx.settings.has("city")&&ctx.i18n.has("hi"));
            ctx.state.set("gone","x");
            ctx.state.status=[ctx.state.delete("gone"),ctx.state.has("gone"),ctx.state.get("missing",5),
              ctx.locale,ctx.nowIso,ctx.sys.cpu,ctx.weather.temp,ctx.device.name,ctx.event.args===ctx.args,
              ctx.t("hi","Hello, {name}",{name:ctx.settings.get("city")}),ctx.t("empty","Резерв"),
              [ctx.settings,ctx.args,ctx.env,ctx.sys,ctx.i18n,event,event.item].every(Object.isFrozen)];
        }"#)).unwrap();
        assert_eq!(out["computed"]["ok"], true);
        assert_eq!(out["state"]["n"], 6);
        assert_eq!(
            out["state"]["status"],
            json!([
                true,
                false,
                5,
                "ru-RU",
                "2026-05-03T03:09:37+03:00",
                5,
                21,
                "Пример",
                true,
                "Привет, Москва",
                "Резерв",
                true
            ])
        );
    }
    #[test]
    fn collection_add_arrays_keep_order_and_created_at() {
        let out = run(sample(
            "check",
            r#"export function check(ctx){
            const c=ctx.collections;
            const a=c.add("log",[{fields:{v:1}},{v:2}],{prepend:false});
            const b=c.prepend("log",[{v:3},{v:4}]);
            const ids=c.get("log").map(row=>row.id);
            const ordered=c.get("log").map(row=>row.v);
            c.update("log",b.id,{v:5});
            ctx.state.status=[ordered,c.get("log")[0].createdAt,c.count("log"),a.v,b.v,
                c.delete("log",row=>row.v>3),c.count("log"),new Set(ids).size];
        }"#,
        ))
        .unwrap();
        assert_eq!(
            out["state"]["status"],
            json!([[3, 4, 1, 2], "2026-05-03T03:09:37+03:00", 4, 2, 3, 2, 2, 4])
        );
    }
    #[test]
    fn ui_dispatch_is_a_proposal_and_read_only_data_stays_frozen() {
        let out = run(sample(
            "check",
            r#"export function check(ctx){
            ctx.ui.dispatch({type:"job.cancel",jobKey:"demo"});
            let rejected=0;
            for(const f of [()=>ctx.settings.city="X",()=>ctx.event.arg="Y",()=>ctx.args.delta=1]) {
                try{f()}catch{rejected++}
            }
            ctx.state.status=rejected;
        }"#,
        ))
        .unwrap();
        assert_eq!(out["state"]["status"], 3);
        assert_eq!(
            out["actions"],
            json!([{"type":"job.cancel","jobKey":"demo"}])
        );
    }
}
#[cfg(test)]
mod large_text {
    use super::*;
    #[test]
    fn unicode_whitespace_split_matches_js_without_exceeding_worker_limits() {
        let input = json!({"function":"run","source":r#"export function run(ctx){
            const word='я'.repeat(12000);
            const s=' \n'+word+'\u00a0 \u2028два \t';
            const sizes=x=>x.map(x=>x.length);
            ctx.state.summary=[sizes(word.split(/\s+/)),sizes(s.split(/\s+/)),sizes(s.split(/\s+/,2)),
                sizes(s.split(/\s+/,0)),sizes(' '.repeat(12000).split(/\s+/)),sizes(''.split(/\s+/)),
                sizes((' '.repeat(1000)+'а').split(/(\s+)/)),sizes('x,y'.split(/,/))];
        }"#,"context":{"event":{},"state":{},"computed":{},"settings":{},"rows":{},"serial":0}});
        let out = run(input).unwrap();
        assert_eq!(
            out["state"]["summary"],
            json!([
                [12000],
                [0, 12000, 3, 0],
                [0, 12000],
                [],
                [0, 0],
                [0],
                [0, 1000, 1],
                [1, 1]
            ])
        );
    }
}
