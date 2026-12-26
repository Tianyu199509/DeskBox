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

pub(super) fn function_name(name: &str) -> bool {
    !name.is_empty()
        && name.len() <= 80
        && name.as_bytes()[0].is_ascii_alphabetic()
        && name.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'_')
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
    let mut ctx = Context::builder()
        .module_loader(Rc::new(IdleModuleLoader))
        .build()
        .map_err(|_| "Не удалось подготовить JavaScript")?;
    let limits = ctx.runtime_limits_mut();
    limits.set_loop_iteration_limit(100_000);
    limits.set_stack_size_limit(8192);
    limits.set_recursion_limit(64);
    limits.set_backtrace_limit(2);
    let payload = Value::String(input["context"].to_string()).to_string();
    let mut program = String::from("\"use strict\";\n(()=>{\nconst data=JSON.parse(");
    program.push_str(&payload);
    program.push_str(r#");
const rows=data.rows, own=(o,k)=>Object.prototype.hasOwnProperty.call(o,k);
let serial=data.serial, notice="";
function bucket(name){ if(!own(data.limits,name))throw Error("collection");return rows[name]||(rows[name]=[]); }
function put(name,v,first){
    const list=bucket(name);
    if(list.length>=data.limits[name])throw Error("limit");
    const record=Object.assign({},v,{id:String(++serial)});
    if(first)list.unshift(record);else list.push(record);
    return record.id;
}
const ctx={
    state:data.state,settings:data.settings,computed:data.computed,env:data.env,args:data.args,
    arg:data.arg,item:data.item,event:data.event,sources:data.sources,
    t:(key,fallback,...values)=>String(fallback||key).replace(/\{(\d+)\}/g,(_,n)=>String(values[n]??"")),
    ui:{toast:(message)=>{notice=String(message).slice(0,150);}},
    collections:{
        get:name=>bucket(name).slice(),append:(name,v)=>put(name,v,false),prepend:(name,v)=>put(name,v,true),
        update:(name,id,v)=>{const item=bucket(name).find(x=>x.id===String(id));if(item)Object.assign(item,v,{id:String(id)});return !!item;},
        remove:(name,id)=>{const list=bucket(name),i=list.findIndex(x=>x.id===String(id));if(i>=0)list.splice(i,1);return i>=0;},
        clear:name=>{bucket(name).length=0;}
    },
    dispatch(a){
        switch(a.type){
            case "state.set":ctx.state[a.key]=a.value;break;
            case "state.toggle":ctx.state[a.key]=!ctx.state[a.key];break;
            case "state.increment":ctx.state[a.key]=Number(ctx.state[a.key]||0)+Number(a.value??1);break;
            case "settings.set":ctx.settings[a.key]=a.value;break;
            case "collection.append":case "collection.prepend":ctx.collections[a.type.slice(11)](a.collection,a.item||a.fields);break;
            case "collection.update":ctx.collections.update(a.collection,a.targetId,a.item||a.fields);break;
            case "collection.remove":ctx.collections.remove(a.collection,a.targetId);break;
            case "toast.show":ctx.ui.toast(a.text||a.message);break;
            default:throw Error("unsupported capability");
        }
    }
};
const invoke=function(){
"#);
    for line in source.lines() {
        let l = line.trim_start();
        program.push_str(
            if l.starts_with("export function ") || l.starts_with("export const ") {
                &l[7..]
            } else {
                line
            },
        );
        program.push('\n');
    }
    program.push_str(&format!(
        "if(typeof {name}==='function')return {name}(ctx,ctx.event);\n"
    ));
    if !matches!(name, "onInit" | "onTick" | "onSettingsChange") {
        program.push_str("throw Error('missing function');\n");
    }
    program.push_str(r#"};
const result=invoke();
if(result && typeof result.then==="function")throw Error("asynchronous script");
return JSON.stringify({state:ctx.state,settings:ctx.settings,computed:ctx.computed,rows,serial,notice});
})()"#);
    let value = ctx
        .eval(Source::from_bytes(program.as_bytes()))
        .map_err(|_| "Ошибка JavaScript. Проверьте код, имя функции и ограничения сценария.")?;
    let s = value
        .as_string()
        .ok_or("Сценарий не вернул данные")?
        .to_std_string()
        .map_err(|_| "Ошибка кодировки")?;
    if s.len() > MAX_OUTPUT {
        return Err("Сценарий вернул больше 768 КБ".into());
    }
    serde_json::from_str(&s).map_err(|_| "Сценарий вернул неверные данные".into())
}

/// Offline CLI regression fixture. Never evaluates a script supplied on the command line.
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
