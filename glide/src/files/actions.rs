use super::{
    FileView,
    operations::{self, Format, Receipt},
    preview::Preview,
    reconnect::ImportTarget,
};
use crate::{library::Library, shell, style::*};
use eframe::egui::*;
use std::{
    fs::{self, File},
    path::{Path, PathBuf},
    sync::mpsc,
};

#[derive(Clone, Copy, PartialEq, Eq)]
pub(super) enum Create {
    Folder,
    Text,
    Markdown,
}

pub(super) enum Prompt {
    Membership(Vec<PathBuf>, bool),
    Attachments(super::attachments::Dialog),
    New(PathBuf, Create, String),
    Website(PathBuf, String, String),
    Rename(PathBuf, String),
    Transfer(Vec<PathBuf>, PathBuf),
    Pack(Vec<PathBuf>, Format),
    Unpack(PathBuf),
    History,
    Undo(usize),
}

enum Action {
    Attachments(super::attachments::Request),
    Create(PathBuf, Create, String),
    Website(PathBuf, String, String),
    Rename(PathBuf, String),
    Transfer(Vec<PathBuf>, PathBuf, bool),
    Pack(Vec<PathBuf>, Format),
    Unpack(PathBuf),
    Undo(usize, Receipt),
}
#[derive(Default)]
pub(super) struct Report {
    receipts: Vec<Receipt>,
    undone: Option<(usize, Receipt)>,
    error: String,
}
impl Report {
    fn push(&mut self, result: Result<Receipt, String>) {
        match result {
            Ok(receipt) => self.receipts.push(receipt),
            Err(msg) if self.error.is_empty() => self.error = msg,
            _ => {}
        }
    }
}

fn create(folder: &Path, kind: Create, name: String) -> Result<Receipt, String> {
    let suffix = match kind {
        Create::Folder => "",
        Create::Text => ".txt",
        Create::Markdown => ".md",
    };
    if !operations::valid_name(&name) {
        return Err("Недопустимое имя".into());
    }
    let name = if name.to_lowercase().ends_with(suffix) {
        name
    } else {
        format!("{name}{suffix}")
    };
    if !operations::valid_name(&name) {
        return Err("Слишком длинное имя".into());
    }
    let out = folder.join(name);
    if kind == Create::Folder {
        fs::create_dir(&out).map_err(|e| e.to_string())?;
    } else {
        File::create_new(&out).map_err(|e| e.to_string())?;
    }
    Ok(Receipt::created(
        if kind == Create::Folder {
            "Новая папка"
        } else {
            "Новый файл"
        },
        out,
    ))
}

fn website(folder: &Path, name: &str, address: &str) -> Result<Receipt, String> {
    use std::io::Write;
    if address.chars().any(char::is_control) || address.len() > 8192 {
        return Err("Некорректный адрес".into());
    }
    let parsed = url::Url::parse(address.trim()).map_err(|_| "Укажите полный адрес сайта")?;
    if !matches!(parsed.scheme(), "https" | "http")
        || parsed.host_str().is_none()
        || !parsed.username().is_empty()
        || parsed.password().is_some()
    {
        return Err("Поддерживаются ссылки HTTP и HTTPS без имени пользователя и пароля".into());
    }
    let mut name = name.trim().to_owned();
    if name.is_empty() {
        name = parsed.host_str().unwrap_or("Сайт").to_owned();
    }
    if !name.to_ascii_lowercase().ends_with(".url") {
        name.push_str(".url");
    }
    if !operations::valid_name(&name) {
        return Err("Недопустимое имя ярлыка".into());
    }
    let out = operations::available(&folder.join(name), false)?;
    let mut file = File::create_new(&out).map_err(|e| e.to_string())?;
    write!(file, "[InternetShortcut]\r\nURL={}\r\n", parsed.as_str())
        .and_then(|_| file.sync_all())
        .map_err(|e| e.to_string())?;
    drop(file);
    Ok(Receipt::created("Ссылка на сайт", out))
}

fn rename(path: PathBuf, name: String) -> Result<Receipt, String> {
    if !operations::valid_name(&name) {
        return Err("Недопустимое имя".into());
    }
    let target = path.with_file_name(name);
    let stamp = operations::stamp(&path)?;
    operations::move_checked(&path, &target, stamp)?;
    Ok(Receipt::moved("Переименование", path, target, stamp))
}
fn transfer(source: &Path, folder: &Path, copy: bool) -> Result<Receipt, String> {
    let output = if copy {
        let dest = operations::available(
            &folder.join(source.file_name().ok_or("Нет имени")?),
            source.is_dir(),
        )?;
        operations::copy_verified(source, &dest)?;
        dest
    } else {
        shell::link(source, folder)?
    };
    Ok(Receipt::created(
        if copy { "Копия" } else { "Ярлык" },
        output,
    ))
}
impl Action {
    fn run_guarded(self, guard: Option<ImportTarget>) -> Report {
        let _pins = if let Some(target) = guard {
            if let Self::Transfer(_, folder, _) = &self
                && target.folder() != folder
            {
                return Report {
                    error: "Папка назначения изменилась. Выберите её ещё раз.".into(),
                    ..Default::default()
                };
            }
            match target.hold() {
                Ok(pins) => pins,
                Err(error) => {
                    return Report {
                        error,
                        ..Default::default()
                    };
                }
            }
        } else {
            Vec::new()
        };
        self.run()
    }
    fn run(self) -> Report {
        let mut report = Report::default();
        match self {
            Self::Attachments(request) => {
                if let Err(e) = request.save(|result| report.push(result)) {
                    report.push(Err(e));
                }
            }
            Self::Create(dir, k, name) => report.push(create(&dir, k, name)),
            Self::Website(folder, name, url) => report.push(website(&folder, &name, &url)),
            Self::Rename(path, name) => report.push(rename(path, name)),
            Self::Transfer(paths, folder, copy) => {
                for path in paths {
                    report.push(transfer(&path, &folder, copy));
                }
            }
            Self::Pack(paths, format) => report.push(
                operations::pack_as(&paths, format).map(|out| Receipt::created("Архив", out)),
            ),
            Self::Unpack(path) => report
                .push(operations::unpack(&path).map(|out| Receipt::created("Распаковка", out))),
            Self::Undo(index, mut receipt) => match receipt.undo() {
                Ok(_) => report.undone = Some((index, receipt)),
                Err(e) => report.error = e,
            },
        }
        report
    }
}

pub(super) fn name(path: &Path) -> String {
    path.file_name()
        .unwrap_or(path.as_os_str())
        .to_string_lossy()
        .into_owned()
}

impl FileView {
    pub(super) fn show_preview(&mut self, ctx: &Context, path: PathBuf) {
        self.preview = Some((ctx.viewport_id(), Preview::start(ctx, path)));
    }

    pub(super) fn prompt(&mut self, ui: &Ui, p: Prompt) {
        let guard = match &p {
            Prompt::Transfer(_, folder) => Some(ImportTarget::new(None, folder)),
            _ => None,
        };
        self.prompt_target(ui, p, guard);
    }

    pub(super) fn prompt_target(&mut self, ui: &Ui, p: Prompt, target: Option<ImportTarget>) {
        self.drop_target = None;
        self.import_target = target;
        self.prompt = Some((ui.ctx().viewport_id(), p));
        ui.ctx().request_repaint();
    }

    pub(super) fn prompt_import(&mut self, ui: &Ui, tab: &crate::model::Tab, p: Prompt) {
        self.prompt_target(ui, p, Some(ImportTarget::new(Some(tab.id), &tab.folder)));
    }
    pub(super) fn new_menu(&mut self, ui: &mut Ui, tab: &crate::model::Tab) {
        let folder = tab.folder.as_path();
        ui.menu_button("Создать", |ui| {
            for (kind, label) in [
                (Create::Folder, "Папку"),
                (Create::Text, "Текстовый файл"),
                (Create::Markdown, "Заметку Markdown"),
            ] {
                if ui.button(label).clicked() {
                    self.prompt(ui, Prompt::New(folder.into(), kind, String::new()));
                    ui.close();
                }
            }
            if ui.button("Ссылку на сайт").clicked() {
                self.prompt(
                    ui,
                    Prompt::Website(folder.into(), String::new(), String::new()),
                );
                ui.close();
            }
        });
        if ui.button("Добавить файлы…").clicked() {
            ui.close();
            if let Some(files) = rfd::FileDialog::new()
                .set_title("Добавить в панель")
                .pick_files()
            {
                self.prompt_import(ui, tab, Prompt::Transfer(files, folder.into()));
            }
        }
        if ui
            .button("Вставить вложения…")
            .on_hover_text("Виртуальные файлы, скопированные в почте или браузере")
            .clicked()
        {
            self.prompt_import(
                ui,
                tab,
                Prompt::Attachments(super::attachments::Dialog::new(ui.ctx(), folder.to_owned())),
            );
            ui.close();
        }
        if ui.button("История операций").clicked() {
            self.prompt(ui, Prompt::History);
            ui.close();
        }
    }

    pub(super) fn tools(&mut self, ui: &mut Ui, paths: Vec<PathBuf>, folder: &Path) {
        if paths.is_empty() {
            return;
        }
        let path = &paths[0];
        if ui.button("Меню Проводника…")
            .on_hover_text("Команды Windows и расширений. Для дополнительных команд нажмите Shift. В истории Glide они не сохраняются.")
            .clicked(){
            ui.close();
            self.notice.check(super::windows_menu::show(&paths,ui.input(|i|i.modifiers.shift)));
        }
        if paths.len() == 1 {
            if ui
                .button("QuickLook    Shift + Пробел")
                .on_hover_text("Отправить путь уже запущенному QuickLook")
                .clicked()
            {
                self.quicklook.toggle(ui.ctx(), path);
                ui.close();
            }
            self.peek_menu(ui, path);
            if ui.button("Просмотр    Пробел").clicked() {
                self.show_preview(ui.ctx(), path.clone());
                ui.close();
            }
            if ui.button("Переименовать    F2").clicked() {
                self.prompt(ui, Prompt::Rename(path.clone(), name(path)));
                ui.close();
            }
            if Format::detect(path).is_some() && ui.button("Извлечь всё…").clicked() {
                self.prompt(ui, Prompt::Unpack(path.clone()));
                ui.close();
            }
        }
        let count = paths.len();
        if ui
            .button(if count > 1 {
                format!("Создать архив · {count}")
            } else {
                "Создать архив…".into()
            })
            .clicked()
        {
            self.prompt(ui, Prompt::Pack(paths.clone(), Format::Zip));
            ui.close();
        }
        if ui.button("Копия или ярлык в…").clicked() {
            ui.close();
            if let Some(dest) = rfd::FileDialog::new()
                .set_directory(folder)
                .set_title("Папка назначения")
                .pick_folder()
            {
                self.prompt(ui, Prompt::Transfer(paths, dest));
            }
        }
    }

    pub(super) fn complete(&mut self, lib: &mut Library) {
        self.quicklook.poll(&mut self.notice);
        let Some(task) = &self.job else {
            return;
        };
        match task.try_recv() {
            Ok(report) => {
                let count = report.receipts.len();
                if let Some(target) = self.drop_target.take() {
                    self.assign_drop(target, &report.receipts);
                }
                if let Some((i, receipt)) = report.undone {
                    if receipt.source.is_some()
                        && let Some(path) = &receipt.undone
                    {
                        self.renamed.push((receipt.output.clone(), path.clone()));
                    }
                    if let Some(slot) = self.history.get_mut(i) {
                        self.notice.set(format!(
                            "Перемещено в «{}»",
                            receipt.undone.as_ref().unwrap().display()
                        ));
                        *slot = receipt;
                    }
                } else {
                    if !report.error.is_empty() {
                        self.notice
                            .set(format!("Готово — {count}. {}", report.error));
                    } else if count == 1 {
                        self.notice
                            .set(format!("Готово · {}", name(&report.receipts[0].output)));
                    } else {
                        self.notice.set(format!("Готово · {count}"));
                    }
                    for receipt in report.receipts {
                        if let Some(from) = &receipt.source {
                            self.renamed.push((from.clone(), receipt.output.clone()));
                        }
                        self.history.push_front(receipt);
                    }
                    self.history.truncate(200);
                }
                if let Some(journal) = &self.journal {
                    self.notice.check(journal.save_history(&self.history));
                }
                lib.refresh();
            }
            Err(mpsc::TryRecvError::Empty) => return,
            Err(_) => self.notice.set("Не удалось завершить операцию"),
        }
        self.job = None;
        self.drop_target = None;
    }

    /// In-panel confirmation, also usable inside small frameless viewports.
    pub(super) fn dialog(&mut self, ui: &mut Ui, root: &crate::model::Tab) -> bool {
        let id = ui.ctx().viewport_id();
        if self.prompt.as_ref().is_none_or(|(v, _)| *v != id) {
            return false;
        }
        let (_, mut prompt) = self.prompt.take().unwrap();
        let mut guard = self.import_target.take();
        if let Some(saved) = &mut guard {
            let current = self
                .trails
                .get(&root.id)
                .and_then(|t| t.stack.last())
                .unwrap_or(root);
            if !saved.waiting(current) {
                self.drop_target = None;
                self.notice
                    .set("Вкладка или папка изменилась. Выберите файлы ещё раз.");
                return false;
            }
        }
        let mut close = ui.input(|i| i.key_pressed(Key::Escape));
        let mut action = None;
        let mut undo = None;
        let mut membership = None;
        ui.spacing_mut().item_spacing = vec2(7., 6.);
        ui.spacing_mut().button_padding = vec2(9., 5.);
        ScrollArea::vertical().id_salt("file-confirm").auto_shrink([false,false]).show(ui,|ui|{
            if !matches!(&prompt,Prompt::Membership(..)) && let Some(target)=&self.drop_target {
                ui.label(format!("Добавить в стопку «{}»",target.title()));
            }
            match &mut prompt {
                Prompt::Membership(paths,detach)=>{
                    let Some(target)=&self.drop_target else {close=true;return;};
                    let verb=if *detach{"Вынуть из стопки"}else{"Добавить в стопку"};
                    caption(ui,&format!("{verb} «{}»? · {}",target.title(),paths.len()));
                    ui.weak("Изменится только состав стопок. Все файлы останутся на месте.");
                    if let Some(path)=paths.first(){path_label(ui,path);}
                    if primary(ui,"Подтвердить").clicked(){membership=Some((paths.clone(),*detach));}
                }
                Prompt::Attachments(dialog)=>action=dialog.ui(ui).map(Action::Attachments),
                Prompt::Website(folder,name,address)=>{
                    caption(ui,"Ссылка на сайт");
                    path_label(ui,folder);
                    ui.add(TextEdit::singleline(address).desired_width(ui.available_width()).hint_text("https://…"));
                    ui.add(TextEdit::singleline(name).desired_width(ui.available_width()).hint_text("Имя ярлыка или пусто"));
                    if ui.add_enabled(!address.trim().is_empty(),Button::new("Создать ярлык")).clicked(){
                        action=Some(Action::Website(folder.clone(),name.clone(),address.clone()));
                    }
                }
                Prompt::New(folder,kind,value)=>{
                    caption(ui,match kind{Create::Folder=>"Новая папка",Create::Text=>"Новый файл TXT",Create::Markdown=>"Новый файл Markdown"});
                    path_label(ui,folder);
                    if edit(ui,value,"Создать") {
                        action=Some(Action::Create(folder.clone(),*kind,value.clone()));
                    }
                }
                Prompt::Rename(path,value)=>{
                    caption(ui,"Переименовать на диске");
                    path_label(ui,path);
                    if edit(ui,value,"Переименовать"){
                        action=Some(Action::Rename(path.clone(),value.clone()));
                    }
                }
                Prompt::Transfer(files,folder)=>{
                    caption(ui,&format!("Добавить объектов · {}",files.len()));
                    path_label(ui,folder);
                    ui.weak("Оригиналы останутся на месте. Копии сверяются с исходными файлами.");
                    ui.horizontal_wrapped(|ui|{
                        for (copy,label) in [(false,"Ярлыки"),(true,"Копии")]{
                            if ui.button(label).clicked(){
                                action=Some(Action::Transfer(files.clone(),folder.clone(),copy));
                            }
                        }
                    });
                }
                Prompt::Pack(files,format)=>{
                    caption(ui,&format!("Создать архив рядом с выбранными объектами? · {}",files.len()));
                    ui.horizontal_wrapped(|ui|{
                        for option in [Format::Zip,Format::Tar,Format::TarGz]{
                            ui.selectable_value(format,option,option.title());
                        }
                    });
                    path_label(ui,&files[0]);
                    if primary(ui,"Упаковать").clicked(){action=Some(Action::Pack(files.clone(),*format));}
                }
                Prompt::Unpack(file)=>{
                    caption(ui,"Извлечь в новую папку рядом с архивом?");
                    path_label(ui,file);
                    if primary(ui,"Извлечь").clicked(){action=Some(Action::Unpack(file.clone()));}
                }
                Prompt::History=>{
                    ui.horizontal(|ui|{
                        close|=glyph(ui,"\u{e72b}","К файлам").clicked();
                        caption(ui,"История операций");
                    });
                    if self.history.is_empty(){ui.weak("Здесь появятся операции с файлами.");}
                    for (i,receipt) in self.history.iter().enumerate() {
                        ui.push_id(i,|ui|{
                            ui.horizontal(|ui|{
                                if receipt.can_undo() && glyph(ui,"\u{e7a7}","Отменить…").clicked(){undo=Some(i);}
                                let path=receipt.undone.as_ref().unwrap_or(&receipt.output);
                                if glyph(ui,FOLDER,"Показать в Проводнике").clicked(){self.notice.check(shell::reveal(path));}
                                ui.add(Label::new(format!("{}    {}    {}", receipt.time,if receipt.undone.is_some() {"Отменено"}else{&receipt.operation},name(path))).truncate()).on_hover_text(path.display().to_string());
                            });
                        });
                    }
                    return;
                }
                Prompt::Undo(i)=>{
                    let Some(receipt)=self.history.get(*i) else{close=true;return;};
                    caption(ui,"Подтвердите отмену");
                    path_label(ui,&receipt.output);
                    if let Some(path)=&receipt.source {
                        ui.weak("Вернуть в исходное место без замены");
                        path_label(ui,path);
                    } else {
                        ui.weak("Перенести в соседнюю папку «Glide Rust — отменённые». Файл останется на диске.");
                    }
                    if primary(ui,"Подтвердить").clicked(){action=Some(Action::Undo(*i,receipt.clone()));}
                }
            }
            close|=ui.button("Отмена").clicked();
        });
        if (membership.is_some() || action.is_some())
            && guard.as_ref().is_some_and(|target| !target.current())
        {
            self.drop_target = None;
            self.notice
                .set("Папка изменилась. Выберите назначение ещё раз.");
            return false;
        }
        if let Some((paths, detach)) = membership {
            if let Some(target) = self.drop_target.take() {
                self.membership = Some((target, paths, detach));
                ui.ctx().request_repaint_of(ViewportId::ROOT);
            }
        } else if let Some(action) = action {
            let (tx, rx) = mpsc::channel();
            self.job = Some(rx);
            let ctx = ui.ctx().clone();
            std::thread::spawn(move || {
                let _ = tx.send(action.run_guarded(guard));
                ctx.request_repaint_of(id);
                ctx.request_repaint_of(ViewportId::ROOT);
            });
        } else if let Some(index) = undo {
            self.prompt(ui, Prompt::Undo(index));
        } else if !close {
            self.import_target = guard;
            self.prompt = Some((id, prompt));
        } else {
            self.drop_target = None;
        }
        true
    }
}

fn path_label(ui: &mut Ui, path: &Path) {
    ui.add(Label::new(path.display().to_string()).truncate())
        .on_hover_text(path.display().to_string());
}

fn edit(ui: &mut Ui, value: &mut String, label: &str) -> bool {
    let edit = ui.add(
        TextEdit::singleline(value)
            .desired_width(ui.available_width())
            .hint_text("Имя"),
    );
    let ok = operations::valid_name(value);
    let button = ui.add_enabled(ok, Button::new(label));
    button.clicked() || (ok && edit.lost_focus() && ui.input(|i| i.key_pressed(Key::Enter)))
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn parity_stack_drop_asks_first_and_assigns_the_actual_copy_name() {
        use crate::{
            files::{Step, Trail},
            model::Tab,
        };
        #[derive(Debug)]
        struct Synthetic(PathBuf);
        impl DroppedFile for Synthetic {
            fn path(&self) -> &Path {
                &self.0
            }
            fn bytes(&self) -> Result<Vec<u8>, String> {
                panic!("До подтверждения нельзя читать содержимое")
            }
        }
        let dir = tempfile::tempdir().unwrap();
        let incoming = dir.path().join("a.txt");
        let dest = dir.path().join("panel");
        fs::create_dir(&dest).unwrap();
        fs::write(&incoming, "новый").unwrap();
        fs::write(dest.join("a.txt"), "прежний").unwrap();
        let mut tab = Tab::new(dest.clone());
        let key = tab.id.to_string();
        let mut view = FileView::new(&serde_json::json!({
            "stacks":{(key.clone()):{"manual":[{"name":"Мои","files":["a.txt","b.txt"]}]}}
        }));
        let mut trail = Trail {
            options: view.stack_settings[&tab.id].clone(),
            filter: Some((0, "Вручную")),
            ..Default::default()
        };
        let ctx = Context::default();
        let mut lib = Library::new(&ctx);
        let input = RawInput {
            dropped_files: vec![std::sync::Arc::new(Synthetic(incoming.clone()))],
            ..Default::default()
        };
        ctx.run_ui(input, |ui| {
            view.grid(ui, &mut lib, &mut tab, &mut trail, &mut Step::Stay, &[]);
        })
        .drop_without_applying_deltas();
        assert!(view.job.is_none());
        assert!(!dest.join("a (2).txt").exists());
        let Some((_, Prompt::Transfer(paths, folder))) = view.prompt.take() else {
            panic!("Окно стопки должно запросить подтверждение переноса");
        };
        assert_eq!(paths.as_slice(), std::slice::from_ref(&incoming));
        assert_eq!(folder, dest);
        view.trails.insert(tab.id, trail);
        let (tx, rx) = mpsc::channel();
        tx.send(Action::Transfer(paths, folder, true).run())
            .ok()
            .unwrap();
        view.job = Some(rx);
        view.complete(&mut lib);
        assert_eq!(fs::read_to_string(incoming).unwrap(), "новый");
        assert_eq!(fs::read_to_string(dest.join("a.txt")).unwrap(), "прежний");
        assert_eq!(fs::read_to_string(dest.join("a (2).txt")).unwrap(), "новый");
        let after = view.value();
        assert_eq!(after["stacks"][&key]["manual"][0]["files"][2], "a (2).txt");
    }
    #[test]
    fn parity_renaming_a_folder_and_undo_carry_settings_and_manual_membership() {
        use crate::{
            model::{Layout, Panel, Tab},
            organize::Organizer,
        };
        let dir = tempfile::tempdir().unwrap();
        let old = dir.path().join("docs");
        let new = dir.path().join("notes");
        fs::create_dir(&old).unwrap();
        let neighbor = dir.path().join("other");
        fs::create_dir(&neighbor).unwrap();
        let mut tab = Tab::new(dir.path().to_owned());
        tab.order = vec![old.clone(), neighbor];
        let key = tab.id.to_string();
        let mut layout = Layout {
            panels: vec![Panel::new(tab)],
            ..Default::default()
        };
        let pref = serde_json::json!({"sort":"Size","descending":true,"list":true,"order":[],"group":"Type","options":{}});
        let value = serde_json::json!({
            "stacks":{(key.clone()):{"manual":[{"name":"Проекты","files":["docs","other"]}]}},
            "folders":{(key.clone()):{"docs":pref,"docs\\nested":pref,"docs-old":pref}}
        });
        let mut view = FileView::new(&value);
        let mut lib = Library::new(&Context::default());
        let mut rules = Organizer::default();
        let mut submit = |view: &mut FileView, action: Action, layout: &mut Layout| {
            let (tx, rx) = mpsc::channel();
            tx.send(action.run()).ok().unwrap();
            view.job = Some(rx);
            view.poll(layout, &mut lib, &mut rules);
        };
        submit(
            &mut view,
            Action::Rename(old.clone(), "notes".into()),
            &mut layout,
        );
        assert!(new.is_dir());
        assert_eq!(layout.panels[0].tabs[0].order[0], new);
        let after = view.value();
        assert_eq!(after["stacks"][&key]["manual"][0]["files"][0], "notes");
        assert_eq!(after["folders"][&key]["notes"]["sort"], "Size");
        assert_eq!(after["folders"][&key]["notes\\nested"]["list"], true);
        assert!(after["folders"][&key]["docs-old"].is_object());
        let undo = Action::Undo(0, view.history[0].clone());
        submit(&mut view, undo, &mut layout);
        assert!(old.is_dir());
        assert_eq!(view.value()["folders"][&key]["docs"]["descending"], true);
        assert_eq!(
            view.value()["stacks"][&key]["manual"][0]["files"][0],
            "docs"
        );
        assert_eq!(layout.panels[0].tabs[0].order[0], old);
    }
    #[test]
    fn url_creation_does_not_execute_or_accept_configuration_injection() {
        let root = tempfile::tempdir().unwrap();
        let path = root.path();
        for invalid in [
            "file:///C:/a",
            "javascript:alert(1)",
            "https://a:b@example.org",
            "https://example.org\nIconFile=bad",
        ] {
            assert!(website(path, "Example", invalid).is_err());
        }
        let created = website(path, "", "https://example.org/проверка").unwrap();
        assert_eq!(name(&created.output), "example.org.url");
        let output = fs::read_to_string(&created.output).unwrap();
        assert!(output.starts_with("[InternetShortcut]\r\nURL=https://example.org/%"));
        let duplicate = website(path, "", "https://example.org/home").unwrap();
        assert_ne!(created.output, duplicate.output);
    }
    #[test]
    fn creation_is_scoped_and_never_overwrites() {
        let base = tempfile::tempdir().unwrap();
        let folder = base.path();
        let file = create(folder, Create::Markdown, "заметка".into()).unwrap();
        assert_eq!(file.output, folder.join("заметка.md"));
        fs::write(&file.output, "original").unwrap();
        assert!(create(folder, Create::Markdown, "заметка.md".into()).is_err());
        assert!(create(folder, Create::Text, r"..\outside".into()).is_err());
        assert!(rename(file.output.clone(), "data:ads".into()).is_err());
        assert_eq!(fs::read_to_string(&file.output).unwrap(), "original");
        let copied = transfer(&file.output, folder, true).unwrap();
        assert_eq!(copied.output, folder.join("заметка (2).md"));
        assert_eq!(fs::read_to_string(copied.output).unwrap(), "original");
    }
}

#[test]
fn import_confirmation_cannot_follow_a_tab_switch_or_rebound_folder() {
    use crate::model::Tab;
    let ctx = Context::default();
    let tmp = tempfile::tempdir().unwrap();
    let tab = Tab::new(tmp.path().join("A"));
    let other = Tab::new(tab.folder.clone());
    let mut renamed = tab.clone();
    renamed.folder = tmp.path().join("B");
    let source = tmp.path().join("note.txt");
    std::fs::write(&source, b"untouched").unwrap();
    for (current, allowed) in [(&tab, true), (&other, false), (&renamed, false)] {
        let mut view = FileView::default();
        ctx.run_ui(Default::default(), |ui| {
            view.prompt_import(
                ui,
                &tab,
                Prompt::Transfer(vec![source.clone()], tab.folder.clone()),
            );
            assert_eq!(view.dialog(ui, current), allowed);
            assert_eq!(view.prompt.is_some(), allowed);
            assert!(view.job.is_none());
        })
        .drop_without_applying_deltas();
        assert!(!tab.folder.exists() && !renamed.folder.exists());
        assert_eq!(std::fs::read(&source).unwrap(), b"untouched");
    }
}

#[test]
fn import_confirmation_cannot_follow_a_physical_folder_swap_with_the_same_tab_and_path() {
    let root = tempfile::tempdir().unwrap();
    let dest = root.path().join("Папка");
    let source = root.path().join("Отчёт.txt");
    fs::create_dir(&dest).unwrap();
    fs::write(&source, b"untouched").unwrap();
    let tab = crate::model::Tab::new(dest.clone());
    let mut view = FileView::default();
    let ctx = Context::default();
    ctx.run_ui(Default::default(), |ui| {
        view.prompt_import(
            ui,
            &tab,
            Prompt::Transfer(vec![source.clone()], dest.clone()),
        );
        fs::rename(&dest, root.path().join("Сдвинулась")).unwrap();
        fs::create_dir(&dest).unwrap();
        assert!(!view.dialog(ui, &tab));
        assert!(view.prompt.is_none() && view.import_target.is_none() && view.job.is_none());
    })
    .drop_without_applying_deltas();
    assert!(fs::read_dir(dest).unwrap().next().is_none());
    assert_eq!(fs::read(source).unwrap(), b"untouched");
}

#[test]
fn import_worker_rechecks_the_physical_target_before_creating_a_copy() {
    let root = tempfile::tempdir().unwrap();
    let dest = root.path().join("Папка");
    let source = root.path().join("Исходник.txt");
    fs::create_dir(&dest).unwrap();
    fs::write(&source, b"untouched").unwrap();
    let tab = crate::model::Tab::new(dest.clone());
    let mut view = FileView::default();
    let ctx = Context::default();
    ctx.run_ui(Default::default(), |ui| {
        view.prompt_import(
            ui,
            &tab,
            Prompt::Transfer(vec![source.clone()], dest.clone()),
        );
        assert!(view.dialog(ui, &tab));
    })
    .drop_without_applying_deltas();
    fs::rename(&dest, root.path().join("Сдвинулась")).unwrap();
    fs::create_dir(&dest).unwrap();
    let action = Action::Transfer(vec![source.clone()], dest.clone(), true);
    let result = action.run_guarded(view.import_target);
    assert!(result.receipts.is_empty() && !result.error.is_empty());
    assert!(fs::read_dir(dest).unwrap().next().is_none());
    assert_eq!(fs::read(source).unwrap(), b"untouched");
}
