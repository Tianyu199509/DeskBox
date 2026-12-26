//! One-shot file picker for an enabled widget. The manifest has no file authority.
//! The explicit selection grants text or folder names for one callback, never a path.
use super::{
    Result,
    graph::{field, key},
    runtime::{Env, Runtime},
};
use eframe::egui::{self, Ui};
use serde_json::{Value, json};
use std::path::PathBuf;

const TEXT_FORMATS: &[&str] = &[
    "txt", "md", "json", "jsonl", "log", "csv", "yaml", "yml", "xml", "ini", "toml", "rst", "tsv",
    "html", "css", "ics", "srt", "vtt", "ass",
];
#[derive(Clone)]
pub(super) struct Pick {
    folder: bool,
    many: bool,
    accept: Vec<String>,
    callback: String,
    output: String,
    job: String,
}
impl Pick {
    pub(super) fn parse(action: &Value) -> Result<Self> {
        let folder = match field(action, "mode") {
            "" | "file" | "files" => false,
            "directory" | "folder" => true,
            _ => return Err("Выберите локальный файл или папку".into()),
        };
        if ["path", "url", "command", "then", "script", "jobResult"]
            .iter()
            .any(|k| action.get(k).is_some())
        {
            return Err("Файл выбирают вручную в окне Glide".into());
        }
        let raw = [field(action, "accept"), field(action, "format")]
            .into_iter()
            .find(|s| !s.trim().is_empty())
            .unwrap_or("");
        let mut accept = vec![];
        for filter in raw.split([',', ';', ' ']).filter(|s| !s.is_empty()) {
            let ext = filter
                .trim()
                .trim_start_matches("*.")
                .trim_start_matches('.')
                .to_ascii_lowercase();
            if !TEXT_FORMATS.contains(&ext.as_str()) {
                return Err("Поддерживаются только текстовые форматы".into());
            }
            if !accept.contains(&ext) {
                accept.push(ext);
            }
        }
        if accept.is_empty() {
            accept = TEXT_FORMATS.iter().copied().map(str::to_owned).collect();
        }
        let output = super::runtime::state_key(field(action, "key")).to_owned();
        let cb = [field(action, "onComplete"), field(action, "fn")]
            .into_iter()
            .find(|v| !v.is_empty())
            .unwrap_or(if output.is_empty() {
                "onFilePickResult"
            } else {
                ""
            });
        if (!output.is_empty() && !key(&output))
            || (!cb.is_empty() && !super::worker::function_name(cb))
        {
            return Err("Укажите допустимое поле или обработчик файла".into());
        }
        let job = ["jobKey", "id", "key"]
            .into_iter()
            .map(|k| field(action, k))
            .find(|v| !v.is_empty())
            .unwrap_or("file.pick");
        if !key(job) {
            return Err("Проверьте имя задания".into());
        }
        Ok(Self {
            folder,
            many: action["multiple"] == true
                || action["allowMultiple"] == true
                || action["mode"] == "files",
            accept,
            callback: cb.to_owned(),
            output,
            job: job.to_owned(),
        })
    }
    fn response(&self, paths: &[PathBuf]) -> Result<Value> {
        if paths.len() > 16 || (!self.many && paths.len() > 1) {
            return Err("Проверьте число выбранных файлов (до 16)".into());
        }
        let mut left = 96 * 1024usize;
        let mut files = Vec::new();
        for path in paths {
            let name = path
                .file_name()
                .and_then(|n| n.to_str())
                .ok_or("Проверьте имя файла")?;
            let ext = if self.folder {
                String::new()
            } else {
                let suffix = path
                    .extension()
                    .and_then(|v| v.to_str())
                    .unwrap_or("")
                    .to_ascii_lowercase();
                if !self.accept.contains(&suffix) {
                    return Err("Расширение файла не подходит для виджета".into());
                }
                format!(".{suffix}")
            };
            let (text, size) =
                super::inputs::chosen_text(path, self.folder, !self.callback.is_empty())?;
            left = left
                .checked_sub(text.len())
                .ok_or("Для одного импорта доступно до 96 КБ текста")?;
            files.push(
                json!({"name":name,"size":size,"extension":ext,"text":text,"isFolder":self.folder}),
            );
        }
        Ok(
            json!({"type":"file.pick","jobKey":self.job,"cancelled":files.is_empty(),"ok":!files.is_empty(),"files":files}),
        )
    }
    fn choose(&self, name: &str) -> Vec<PathBuf> {
        let dialog = rfd::FileDialog::new().set_title(format!("Поделиться с виджетом «{name}»"));
        if self.folder {
            if self.many {
                dialog.pick_folders().unwrap_or_default()
            } else {
                dialog.pick_folder().into_iter().collect()
            }
        } else {
            let dialog = dialog.add_filter("Текст", &self.accept);
            if self.many {
                dialog.pick_files().unwrap_or_default()
            } else {
                dialog.pick_file().into_iter().collect()
            }
        }
    }
}
impl Runtime {
    pub(super) fn request_pick(&mut self, action: &Value) -> Result<()> {
        if !self.host_live || self.js.preview || self.pick.is_some() {
            return Err("Выбор файла доступен только в рабочем виджете без других запросов".into());
        }
        let pick = Pick::parse(action)?;
        if !pick.callback.is_empty() && !self.js.enabled {
            return Err("Сначала разрешите сценарий виджета".into());
        }
        if self.inputs.state(&pick.output).is_some() {
            return Err("Поле источника нельзя перезаписать".into());
        }
        self.pick = Some(pick);
        Ok(())
    }
    fn deliver_pick(&mut self, doc: &Value, pick: &Pick, result: Value) -> Result<()> {
        let mut next = self.clone();
        if !pick.output.is_empty() && result["ok"] == true {
            if self.inputs.state(&pick.output).is_some() {
                return Err("Поле источника нельзя перезаписать".into());
            }
            next.state
                .insert(pick.output.clone(), result["files"][0]["name"].clone());
            if !next.within_quota() {
                return Err("Слишком много данных виджета".into());
            }
        }
        if !pick.callback.is_empty() {
            let env = Env {
                doc,
                item: &Value::Null,
                value: &Value::Null,
            };
            next.begin_js(&env, &json!({"fn":pick.callback,"jobResult":result}))?;
        }
        *self = next;
        Ok(())
    }
    pub(super) fn pick_ui(&mut self, ui: &mut Ui, doc: &Value, ready: bool) {
        let Some(pick) = &self.pick else { return };
        if !self.host_live || self.js.preview || (!pick.callback.is_empty() && !self.js.enabled) {
            self.pick = None;
            return;
        }
        let mut decision = None;
        ui.group(|ui|{
            ui.strong(field(doc,"name"));
            ui.label(if pick.folder||pick.callback.is_empty(){"Виджет сможет сохранить выбранное имя. Полный путь останется скрыт."}
                else{"Виджет и его сценарий получат имя и текст выбранного файла. Они могут сохранить эти данные. Путь к файлу останется скрыт."});
            if !pick.folder {ui.weak(format!("До 96 КБ  ·  {}",pick.accept.join(", ")));}
            ui.horizontal_wrapped(|ui|{
                if ui.add_enabled(ready&&!crate::testing(),egui::Button::new(if pick.folder{"Выбрать папку…"}else{"Выбрать файл…"})).clicked(){decision=Some(true);}
                if ui.add_enabled(ready,egui::Button::new("Отмена")).clicked(){decision=Some(false);}
            });
        });
        if let Some(choose) = decision
            && let Some(pick) = self.pick.take()
        {
            let paths = if choose {
                pick.choose(field(doc, "name"))
            } else {
                vec![]
            };
            if let Err(e) = pick
                .response(&paths)
                .and_then(|data| self.deliver_pick(doc, &pick, data))
            {
                self.error = e;
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;
    fn ask() -> Value {
        json!({"type":"file.pick","mode":"file","accept":".txt,.md","onComplete":"onFileLoaded"})
    }
    #[test]
    fn only_user_confirmed_local_text_enters_the_callback() {
        let tmp = tempfile::tempdir().unwrap();
        let first = tmp.path().join("Образец.MD");
        fs::write(&first, "\u{feff}Данные для проверки").unwrap();
        let spec = Pick::parse(&ask()).unwrap();
        let data = spec.response(std::slice::from_ref(&first)).unwrap();
        assert_eq!(data["files"][0]["name"], "Образец.MD");
        assert_eq!(data["files"][0]["text"], "Данные для проверки");
        assert_eq!(data["cancelled"], false);
        assert!(
            !data
                .to_string()
                .contains(&*tmp.path().file_name().unwrap().to_string_lossy())
        );
        assert_eq!(spec.response(&[]).unwrap()["cancelled"], true);
        assert!(spec.response(&[first.clone(), first.clone()]).is_err());
        let exe = tmp.path().join("other.exe");
        fs::write(&exe, "не читать").unwrap();
        assert!(spec.response(&[exe]).is_err());
        fs::write(&first, "a".repeat(97 * 1024)).unwrap();
        assert!(spec.response(&[first]).is_err());
    }
    #[test]
    fn file_prompt_is_not_a_grant_or_an_automatic_action() {
        let doc = json!({"script":{"inline":"export function onFileLoaded(ctx){}"}});
        let env = Env {
            doc: &doc,
            item: &Value::Null,
            value: &Value::Null,
        };
        let mut r = Runtime::new(&doc);
        assert!(r.dispatch(&env, &ask()).is_err());
        r.host_live = true;
        assert!(r.dispatch(&env, &ask()).is_err());
        r.js.enabled = true;
        r.dispatch(&env, &ask()).unwrap();
        assert!(r.pick.is_some());
        assert!(!serde_json::to_string(&r).unwrap().contains("onFileLoaded"));
        assert!(r.dispatch(&env, &ask()).is_err());
        for extra in [
            json!({"path":"C:/auto"}),
            json!({"accept":"*.dll"}),
            json!({"onComplete":"process.exit()"}),
            json!({"mode":"url"}),
        ] {
            let mut action = ask();
            action
                .as_object_mut()
                .unwrap()
                .extend(extra.as_object().unwrap().clone());
            assert!(Pick::parse(&action).is_err());
        }
    }

    #[test]
    fn only_name_requested_does_not_open_or_decode_the_selected_file() {
        let tmp = tempfile::tempdir().unwrap();
        let path = tmp.path().join("Имя.txt");
        std::fs::write(&path, vec![0u8; 512 * 1024 + 1]).unwrap();
        let pick = Pick::parse(&json!({"type":"file.pick","key":"fileLabel"})).unwrap();
        let value = pick.response(&[path]).unwrap();
        assert_eq!(value["files"][0]["text"], "");
        assert_eq!(value["files"][0]["name"], "Имя.txt");
    }
}
