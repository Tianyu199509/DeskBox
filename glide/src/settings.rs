use crate::{
    model, shell,
    style::*,
    workspace::{Desk, Dialog},
};
use eframe::egui::*;
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::{
    fs,
    path::{Path, PathBuf},
};
#[derive(Debug, Serialize, Deserialize)]
#[serde(default)]
pub struct Options {
    pub keys: [u8; 4],
    pub surface: u8,
    pub dim: u8,
    pub vertical: bool,
    pub reverse: bool,
    pub compact: bool,
    pub previews: bool,
    pub double_ctrl: bool,
    pub desktop_click: bool,
    pub discover: crate::find::Preferences,

    pub everything: bool,
    pub hover: bool,
    pub mask: bool,
    pub unified: bool,
    pub screen_memory: bool,
    pub auto_backup: bool,
    color: usize,
    tone: f32,
    animation: usize,
}
impl Default for Options {
    fn default() -> Self {
        Self {
            keys: [9, 10, 11, 6],
            surface: 0,
            dim: 65,
            vertical: false,
            reverse: false,
            compact: false,
            previews: false,
            double_ctrl: false,
            desktop_click: false,
            discover: Default::default(),
            everything: false,
            hover: false,
            mask: false,
            unified: false,
            screen_memory: true,
            auto_backup: true,
            color: 0,
            tone: 1.,
            animation: 1,
        }
    }
}
impl Options {
    pub fn read(data: &Value, ctx: &Context, dark: bool) -> Self {
        let mut opt: Self = serde_json::from_value(data["options"].clone()).unwrap_or_default();
        opt.discover.validate();
        opt.dim = opt.dim.clamp(20, 95);
        opt.surface = opt.surface.min(3);
        opt.color = opt.color.min(7);
        opt.animation = opt.animation.min(2);
        opt.tone = opt.tone.clamp(0., 1.);
        opt.keys = opt.keys.map(|n| if n <= 12 { n } else { 0 });
        opt.apply(ctx, dark);
        opt
    }
    fn apply(&self, ctx: &Context, dark: bool) {
        theme(ctx, dark);
        let color = swatch(self.color, dark);
        ctx.global_style_mut(|s| {
            s.visuals.hyperlink_color = color;
            s.visuals.selection.stroke.color = color;
            s.visuals.selection.bg_fill = color.gamma_multiply(0.3);
            s.animation_time = [0.24, 0.13, 0.0][self.animation];
        });
        ctx.data_mut(|d| d.insert_temp(Id::unique("tint-strength"), self.tone));
        ctx.request_repaint();
    }
}
fn swatch(index: usize, dark: bool) -> Color32 {
    let [r, g, b] = [
        [122, 162, 247],
        [167, 139, 250],
        [244, 114, 182],
        [251, 113, 133],
        [251, 146, 60],
        [250, 204, 21],
        [74, 222, 128],
        [45, 212, 191],
    ][index];
    if dark {
        Color32::from_rgb(r, g, b)
    } else {
        Color32::from_rgb(
            (r as f32 * 0.65) as u8,
            (g as f32 * 0.65) as u8,
            (b as f32 * 0.65) as u8,
        )
    }
}
fn card(ui: &mut Ui, name: &str, action: impl FnOnce(&mut Ui)) {
    Frame::new()
        .inner_margin(Margin::symmetric(14, 7))
        .fill(layer(ui))
        .corner_radius(14)
        .show(ui, |ui| {
            ui.set_width(ui.available_width());
            ui.horizontal(|ui| {
                ui.label(name);
                ui.with_layout(Layout::right_to_left(Align::Center), action);
            });
        });
}
fn toggle(ui: &mut Ui, label: &str, on: &mut bool) {
    card(ui, label, |ui| {
        let (r, res) = ui.allocate_exact_size(vec2(42., 24.), Sense::click());
        if res.on_hover_cursor(CursorIcon::PointingHand).clicked() {
            *on = !*on
        }
        let id = ui.make_persistent_id(label);
        let t = ui.ctx().animate_bool(id, *on);
        ui.painter()
            .rect_filled(r, 12, if *on { accent(ui) } else { raised(ui) });
        ui.painter().circle_filled(
            r.left_center() + vec2(12. + 18. * t, 0.),
            9.,
            if *on { on_accent(ui) } else { quiet(ui) },
        );
    });
}
fn storage(base: &Path) -> Result<PathBuf, String> {
    let root = base.to_owned();
    fs::create_dir_all(&root).map_err(|e| e.to_string())?;
    for i in 1..=10000 {
        let path = root.join(format!("Панель {i}"));
        match fs::create_dir(&path) {
            Ok(()) => return Ok(path),
            Err(e) if e.kind() == std::io::ErrorKind::AlreadyExists => {}
            Err(e) => return Err(e.to_string()),
        }
    }
    Err("Задайте имя новой папки вручную".into())
}
impl Desk {
    pub fn settings(&mut self, ui: &mut Ui) {
        title(ui, "Настройки");
        ui.add_space(8.);
        ui.horizontal_wrapped(|ui| {
            for (index, name) in [
                "Оформление",
                "Панели",
                "Управление",
                "Данные",
                "Поиск",
                "О программе",
            ]
            .into_iter()
            .enumerate()
            {
                ui.selectable_value(&mut self.settings_page, index, name);
            }
        });
        ui.add_space(10.);
        ScrollArea::vertical().id_salt(("preferences",self.settings_page)).auto_shrink([false,false]).show(ui,|ui|{
            ui.set_width(ui.available_width());
            match self.settings_page{
                0=>{
                    caption(ui,"СТЕКЛО");
                    let before=(self.layout.dark,self.options.tone,self.options.color,self.options.animation);
                    card(ui,"Тема",|ui|{ui.selectable_value(&mut self.layout.dark,false,"Светлая");ui.selectable_value(&mut self.layout.dark,true,"Тёмная");});
                    card(ui,"Оттенок",|ui|{ui.add(Slider::new(&mut self.options.tone,0.0..=1.0).show_value(false));});
                    card(ui,"Цвет акцента",|ui|{
                        for i in (0..8).rev(){
                            let (r,res)=ui.allocate_exact_size(Vec2::splat(24.),Sense::click());
                            ui.painter().circle_filled(r.center(),9.,swatch(i,self.layout.dark));
                            if self.options.color==i{ui.painter().circle_stroke(r.center(),12.,Stroke::new(1.5,ui.visuals().text_color()));}
                            if res.on_hover_cursor(CursorIcon::PointingHand).clicked(){self.options.color=i}
                        }
                    });
                    card(ui,"Анимация",|ui|{
                        for (i,name) in ["Плавная","Обычная","Выкл."].into_iter().enumerate().rev(){ui.selectable_value(&mut self.options.animation,i,name);}
                    });
                    if before!=(self.layout.dark,self.options.tone,self.options.color,self.options.animation){self.options.apply(ui.ctx(),self.layout.dark);}
                    ui.add_space(13.);
                    self.appearance(ui);
                    caption(ui,"ФАЙЛЫ");
                    card(ui,"Размер значков",|ui|{ui.add(Slider::new(&mut self.layout.icon_size,24.0..=68.0).step_by(2.).suffix(" пт"));});
                    toggle(ui,"Открывать одним щелчком",&mut self.layout.single_click);
                    toggle(ui,"Миниатюры изображений вместо значков",&mut self.options.previews);
                }
                1=>{
                    caption(ui,"КАПСУЛЫ");
                    toggle(ui,"Собирать свёрнутые панели в одну полоску",&mut self.options.unified);
                    if self.options.unified{
                      card(ui,"Ориентация",|ui|{ui.selectable_value(&mut self.options.vertical,true,"Вертикально");ui.selectable_value(&mut self.options.vertical,false,"Горизонтально");});
                      toggle(ui,"Обратный порядок",&mut self.options.reverse);
                      toggle(ui,"Только значки",&mut self.options.compact);
                    }
                    toggle(ui,"Разворачивать при наведении",&mut self.options.hover);
                    toggle(ui,"Скрывать названия папок в капсулах",&mut self.options.mask);
                    toggle(ui,"Запоминать положение на разных мониторах",&mut self.options.screen_memory);
                    ui.horizontal_wrapped(|ui|{
                        for (collapse,label) in [(true,"Свернуть все"),(false,"Развернуть все")]{
                            if ui.button(label).clicked(){
                                for p in &mut self.layout.panels{p.collapsed=collapse;}
                                for p in &mut self.pins{p.collapsed=collapse;}
                                self.visible=true;
                            }
                        }
                        if ui.button("Вернуть в центр").clicked(){
                            self.bar=[90.,60.];self.display=Default::default();
                            for (i,p) in self.layout.panels.iter_mut().enumerate(){p.x=70.+(i%9) as f32*32.;p.y=p.x;}
                            for (i,p) in self.pins.iter_mut().enumerate(){p.x=230.+i as f32*28.;p.y=p.x-100.;}
                        }
                    });
                    ui.add_space(13.);caption(ui,"ПАПКИ");
                    ui.horizontal_wrapped(|ui|{
                        if ui.button("Создать панель").clicked(){match storage(&crate::files::storage_root(&self.layout, &self.path)){
                            Ok(p)=>self.add(p,None),Err(e)=>self.files.notice.set(e)
                        }}
                        if ui.button("Подключить папку…").clicked(){self.pick(None);}
                        if ui.button("Задачи и заметки…").clicked()
                            && let Some(dir)=rfd::FileDialog::new().set_title("Выберите папку данных DeskBox или отдельного виджета").pick_folder(){
                            self.persist_extras();
                            let mut staged=self.layout.clone();
                            match crate::migration::merge(&dir,&mut staged){
                                Ok((0,0))=>self.files.notice.set("Подходящих новых записей нет"),
                                Ok((tasks,notes))=>self.dialog=Some(Dialog::Migrate(staged.extras,tasks,notes)),
                                Err(e)=>self.files.notice.set(e)
                            }
                        }
                        if ui.button("Панели DeskBox…").clicked(){
                            let mut dialog=rfd::FileDialog::new().set_title("Раскладка DeskBox").add_filter("JSON",&["json"]);
                            if !crate::testing() && let Some(p)=model::upstream_path(){dialog=dialog.set_directory(p.parent().unwrap()).set_file_name("widget-layout.json");}
                            if let Some(path)=dialog.pick_file(){match model::import(&path){
                                Ok(mut v)=>{v.dark=self.layout.dark;v.single_click=self.layout.single_click;v.icon_size=self.layout.icon_size;
                                    self.persist_extras();v.extras=self.layout.extras.clone();v.extras["screens"]=Value::Null;
                                    self.dialog=Some(Dialog::Restore(v));}
                                Err(e)=>self.files.notice.set(e)
                            }}
                        }
                    });
                    self.files.storage_ui(ui,&mut self.layout,&mut self.lib,&self.path);
                    ui.weak("Для импорта панелей выберите widget-layout.json, а для записей — папку данных DeskBox или отдельного виджета. Исходники останутся на месте.");
                }
                2=>{
                    caption(ui,"ГЛОБАЛЬНЫЕ СОЧЕТАНИЯ");
                    for (i,label) in ["Поверх окон","Открыть поиск","Буфер обмена","Быстрая запись"].into_iter().enumerate(){
                        card(ui,label,|ui|{
                            let name=|n:u8| if n==0{"Выкл.".into()}else{format!("Ctrl + Alt + F{n}")};
                            ComboBox::from_id_salt(i).width(152.).selected_text(name(self.options.keys[i])).show_ui(ui,|ui|{
                                for n in 0..=12{
                                    if n==0||!self.options.keys.contains(&n)||self.options.keys[i]==n{ui.selectable_value(&mut self.options.keys[i],n,name(n));}
                                }
                            });
                        });
                    }
                    ui.weak("Новые сочетания заработают после перезапуска Glide Rust.");
                    if self.hotkey_error{ui.colored_label(accent(ui),"Одно из сочетаний уже занято.");}
                    toggle(ui,"Двойное нажатие Ctrl открывает поиск",&mut self.options.double_ctrl);
                    toggle(ui,"Двойной щелчок по пустому рабочему столу скрывает или показывает панели",&mut self.options.desktop_click);
                    self.windows_settings(ui);
                    toggle(ui,"Искать файлы в локальном Everything",&mut self.options.everything);
                    ui.weak("Ctrl + Tab   Следующая вкладка     F5   Обновить     Пробел   Просмотр");
                    ui.weak("Backspace   Назад     Ctrl + щелчок   Выбрать несколько     F2   Переименовать");
                    ui.weak("Потяните за полоски слева для перемещения или за нижний правый угол для изменения размера.");
                }
                3=>self.copies(ui),
                4=>self.discovery_settings(ui),
                _=>{
                    ui.label(RichText::new(format!("Glide Rust   {}",env!("CARGO_PKG_VERSION"))).font(bold(19.)));
                    ui.label("Неофициальный форк DeskBox 1.6.5 для Windows. Оригинал © 2026 Tianyu Zhu. Проект независим от автора оригинала и не имеет его одобрения.");
                    ui.weak("GPL-3.0-only   ·   Rust   ·   Визуальное оформление по Smooth 0.6.0");
                    if ui.button("Открыть папку данных").clicked() && let Some(dir)=self.path.parent(){self.files.notice.check(shell::open(dir));}
                    self.check_updates(ui);
                    ui.hyperlink_to("Исходный код этой ветки","https://github.com/Falmz/Glide/tree/rust-only/glide");
                }
            }
        });
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn managed_no_reuse() {
        let t = tempfile::tempdir().unwrap();
        let p = storage(t.path()).unwrap();
        let q = storage(t.path()).unwrap();
        assert!(p.is_dir() && q.is_dir() && p != q && p.starts_with(t.path()));
    }
}
