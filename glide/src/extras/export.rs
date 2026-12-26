//! Task export compatible with the DeskBox 1.6.5 detail and overview sheets.
//! Every text cell uses inlineStr (no formulas, hyperlinks, macros or external relationships).
use super::*;
use chrono::NaiveDateTime;
use std::{
    collections::BTreeMap,
    io::{self, Write},
    path::Path,
};
use zip::{ZipWriter, write::SimpleFileOptions};
const COLORS: [&str; 9] = [
    "Без метки",
    "Красная",
    "Оранжевая",
    "Жёлтая",
    "Зелёная",
    "Синяя",
    "Фиолетовая",
    "Бирюзовая",
    "Розовая",
];
const FILL: [&str; 10] = [
    "273B54", "F0F2F6", "FFDEDE", "FFE4CB", "FFF1C0", "D8F1DD", "D6E8FF", "E9DFFF", "CFF2EC",
    "FFDFEA",
];
const HEAD: [&str; 11] = [
    "Задача",
    "Состояние",
    "Важность",
    "Метка",
    "Срок",
    "Расписание",
    "Шаги",
    "Заметки",
    "Создана",
    "Завершена",
    "Вложения",
];
#[derive(Default)]
pub(super) struct Export {
    pub open: bool,
    state: u8,
    important: bool,
    colors: u16,
    basis: u8,
    range: u8,
    start: String,
    end: String,
    job: Option<Receiver<Result<String, String>>>,
}
fn date(raw: &str) -> Option<NaiveDate> {
    let d = raw.get(..10)?;
    NaiveDate::parse_from_str(d, "%Y-%m-%d")
        .or_else(|_| NaiveDate::parse_from_str(d, "%d.%m.%Y"))
        .ok()
}
fn stamp(task: &Task, finish: bool) -> &str {
    let (field, old) = if finish {
        (task.completed_at.as_deref(), "updatedAt")
    } else {
        (task.created_at.as_deref(), "createdAt")
    };
    field.or_else(|| task.mcp[old].as_str()).unwrap_or("")
}
impl Export {
    fn period(&self, today: NaiveDate) -> Result<Option<(NaiveDate, NaiveDate)>, String> {
        use chrono::Days;
        Ok(Some(match self.range {
            1 => (today, today),
            2 => (today.checked_sub_days(Days::new(6)).unwrap_or(today), today),
            3 => {
                let first = today.with_day(1).unwrap();
                (
                    first,
                    first
                        .checked_add_months(Months::new(1))
                        .and_then(|d| d.pred_opt())
                        .unwrap_or(today),
                )
            }
            4 => {
                let (Some(a), Some(b)) = (date(self.start.trim()), date(self.end.trim())) else {
                    return Err("Укажите обе даты в формате ДД.ММ.ГГГГ".into());
                };
                if a > b {
                    return Err("Начало периода позже окончания".into());
                }
                (a, b)
            }
            _ => return Ok(None),
        }))
    }
    fn select<'a>(&self, tasks: &'a [Task], today: NaiveDate) -> Result<Vec<&'a Task>, String> {
        let span = self.period(today)?;
        let basis = if self.state == 2 { 2 } else { self.basis };
        let mut out = vec![];
        for task in tasks {
            let day = match basis {
                1 => date(stamp(task, false)),
                2 if task.done => date(stamp(task, true)),
                2 => None,
                _ => task.due(),
            };
            if (self.state == 1 && task.done)
                || (self.state == 2 && !task.done)
                || self.important && !task.important
                || self.colors != 0 && self.colors & (1 << task.marker.min(8)) == 0
                || span.is_some_and(|(a, b)| day.is_none_or(|d| d < a || d > b))
            {
                continue;
            }
            out.push((day, task));
        }
        out.sort_by_key(|(date, _)| *date);
        Ok(out.into_iter().map(|(_, t)| t).collect())
    }
    pub fn ui(&mut self, ui: &mut Ui, tasks: &[Task], now: NaiveDateTime, status: &mut String) {
        if let Some(job) = &self.job {
            match job.try_recv() {
                Ok(res) => *status = res.unwrap_or_else(|e| e),
                Err(mpsc::TryRecvError::Empty) => {
                    ui.spinner();
                    ui.label("Сохраняю таблицу…");
                    ui.ctx().request_repaint_after(Duration::from_millis(120));
                    return;
                }
                _ => *status = "Экспорт не завершён".into(),
            }
            self.open = false;
            self.job = None;
            return;
        }
        ScrollArea::vertical()
            .id_salt("task-export")
            .show(ui, |ui| {
                ui.horizontal_wrapped(|ui| {
                    if ui.button("Назад").clicked() {
                        self.open = false;
                    }
                    ui.strong("Экспорт задач");
                });
                ui.horizontal_wrapped(|ui| {
                    for (i, title) in ["Все", "Активные", "Готовые"].into_iter().enumerate()
                    {
                        ui.selectable_value(&mut self.state, i as u8, title);
                    }
                    ui.checkbox(&mut self.important, "Важные");
                });
                ui.horizontal_wrapped(|ui| {
                    if self.state == 2 {
                        ui.weak("По дате завершения");
                    } else {
                        for (i, name) in ["По сроку", "По созданию", "По завершению"]
                            .into_iter()
                            .enumerate()
                        {
                            ui.selectable_value(&mut self.basis, i as u8, name);
                        }
                    }
                });
                ui.horizontal_wrapped(|ui| {
                    for (i, label) in ["За всё время", "Сегодня", "7 дней", "Этот месяц", "Период"]
                        .into_iter()
                        .enumerate()
                    {
                        ui.selectable_value(&mut self.range, i as u8, label);
                    }
                });
                if self.range == 4 {
                    ui.horizontal_wrapped(|ui| {
                        for d in [&mut self.start, &mut self.end] {
                            ui.add(
                                TextEdit::singleline(d)
                                    .char_limit(10)
                                    .desired_width(98.)
                                    .hint_text("ДД.ММ.ГГГГ"),
                            );
                        }
                    });
                }
                ui.horizontal_wrapped(|ui| {
                    if ui.selectable_label(self.colors == 0, "Все метки").clicked() {
                        self.colors = 0;
                    }
                    for (i, label) in COLORS.into_iter().enumerate() {
                        if ui
                            .selectable_label(self.colors & (1 << i) != 0, label)
                            .clicked()
                        {
                            self.colors ^= 1 << i;
                        }
                    }
                });
                ui.separator();
                let selected = match self.select(tasks, now.date()) {
                    Ok(v) => v,
                    Err(e) => {
                        ui.weak(e);
                        return;
                    }
                };
                let done = selected.iter().filter(|t| t.done).count();
                ui.label(format!(
                    "Всего {} · готово {done} · осталось {}",
                    selected.len(),
                    selected.len() - done
                ));
                ui.weak(
                    "В таблице будут описания, шаги и имена вложений. Сохраните её в новом файле.",
                );
                ui.horizontal_wrapped(|ui| {
                    for (format, name) in [("xlsx", "Excel · 2 листа"), ("csv", "CSV · UTF-8")]
                    {
                        if ui
                            .add_enabled(!selected.is_empty(), Button::new(name))
                            .clicked()
                            && !isolated()
                            && let Some(path) = rfd::FileDialog::new()
                                .set_file_name(format!("Задачи-{}.{format}", now.date()))
                                .add_filter(name, &[format])
                                .save_file()
                        {
                            let rows: Vec<_> = selected.iter().copied().cloned().collect();
                            let (tx, rx) = mpsc::channel();
                            self.job = Some(rx);
                            std::thread::spawn(move || {
                                let _ = tx.send(save(&path, &rows, now, format));
                            });
                        }
                    }
                });
                for t in selected.iter().take(5) {
                    ui.add(Label::new(&t.text).truncate());
                }
            });
    }
}
fn details(t: &Task, now: NaiveDateTime) -> Vec<String> {
    let mut due = t.date.clone().unwrap_or_default();
    if let Some(time) = &t.time
        && !due.is_empty()
    {
        due.push(' ');
        due.push_str(time);
    }
    let mut schedule = vec![];
    if t.overdue(now) {
        schedule.push("Просрочена");
    }
    if t.repeat != Repeat::None {
        schedule.push(t.repeat.caption());
    }
    let mut steps = Vec::new();
    if !t.steps.is_empty() {
        steps.push(format!(
            "{}/{}",
            t.steps.iter().filter(|s| s.0).count(),
            t.steps.len()
        ));
    }
    for (done, text) in &t.steps {
        steps.push(format!("[{}] {text}", if *done { "✓" } else { " " }));
    }
    let mut files: Vec<_> = t
        .files
        .iter()
        .filter_map(|p| p.file_name())
        .map(|name| name.to_string_lossy().into_owned())
        .collect();
    files.extend(
        t.mcp["attachments"]
            .as_array()
            .into_iter()
            .flatten()
            .filter_map(|f| f["fileName"].as_str().map(str::to_owned)),
    );
    let time = |s: &str| s.chars().take(16).collect::<String>().replace('T', " ");
    vec![
        t.text.clone(),
        if t.done {
            "Готово"
        } else {
            "В работе"
        }
        .into(),
        if t.important { "★ Важная" } else { "" }.into(),
        COLORS[t.marker.min(8) as usize].into(),
        due,
        schedule.join(" · "),
        steps.join("\n"),
        t.notes.clone(),
        time(stamp(t, false)),
        if t.done {
            time(stamp(t, true))
        } else {
            String::new()
        },
        files.join("\n"),
    ]
}
fn csv_field(s: &str) -> String {
    if s.trim_start_matches(|c: char| c.is_whitespace() || c.is_control() || c == '\u{feff}')
        .starts_with(['=', '+', '-', '@', '＝', '＋', '－', '＠'])
    {
        format!("'{s}")
    } else {
        s.into()
    }
}
fn encode_text(s: &str) -> String {
    let mut budget = 32767usize;
    let mut out = String::new();
    for c in s.chars().filter(|&c| {
        matches!(c, '\t' | '\n' | '\r') || (c >= ' ' && c != '\u{fffe}' && c != '\u{ffff}')
    }) {
        if c.len_utf16() > budget {
            break;
        }
        budget -= c.len_utf16();
        match c {
            '<' => out.push_str("&lt;"),
            '>' => out.push_str("&gt;"),
            '&' => out.push_str("&amp;"),
            _ => out.push(c),
        }
    }
    out
}

const SS: &str = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
const REL: &str = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
const PKG: &str = "http://schemas.openxmlformats.org/package/2006/relationships";
fn styles() -> String {
    let fills=FILL.iter().map(|c|format!(r#"<fill><patternFill patternType="solid"><fgColor rgb="FF{c}"/><bgColor indexed="64"/></patternFill></fill>"#)).collect::<String>();
    let formats=(0..10).map(|n|format!(r#"<xf numFmtId="0" fontId="{}" fillId="{}" borderId="0" xfId="0" applyFont="1" applyFill="1" applyAlignment="1"><alignment vertical="center" wrapText="1"/></xf>"#,usize::from(n==0),n+2)).collect::<String>();
    format!(
        r#"<styleSheet xmlns="{SS}"><fonts count="2"><font><sz val="11"/><name val="Calibri"/></font><font><b/><color rgb="FFFFFFFF"/><sz val="11"/><name val="Calibri"/></font></fonts><fills count="12"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill>{fills}</fills><borders count="1"><border><left/><right/><top/><bottom/><diagonal/></border></borders><cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs><cellXfs count="11"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0" applyAlignment="1"><alignment vertical="center" wrapText="1"/></xf>{formats}</cellXfs><cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles></styleSheet>"#
    )
}
type Book = ZipWriter<std::fs::File>;
fn entry(book: &mut Book, name: &str, xml: &str) -> io::Result<()> {
    book.start_file(name, SimpleFileOptions::default())?;
    write!(
        book,
        r#"<?xml version="1.0" encoding="UTF-8" standalone="yes"?>{xml}"#
    )
}
fn begin(book: &mut Book, id: usize, widths: &[usize]) -> io::Result<()> {
    let cols = widths
        .iter()
        .enumerate()
        .map(|(i, w)| {
            format!(
                r#"<col min="{0}" max="{0}" width="{w}" customWidth="1"/>"#,
                i + 1
            )
        })
        .collect::<String>();
    entry(
        book,
        &format!("xl/worksheets/sheet{id}.xml"),
        &format!(
            r#"<worksheet xmlns="{SS}"><sheetViews><sheetView workbookViewId="0"><pane ySplit="1" topLeftCell="A2" activePane="bottomLeft" state="frozen"/></sheetView></sheetViews><cols>{cols}</cols><sheetData>"#
        ),
    )
}
fn line(
    book: &mut Book,
    n: usize,
    cells: &[impl AsRef<str>],
    header: bool,
    color: Option<u8>,
) -> io::Result<()> {
    let lines = cells
        .iter()
        .map(|s| s.as_ref().lines().take(8).count())
        .max()
        .unwrap_or(1)
        .clamp(1, 8);
    write!(
        book,
        r#"<row r="{n}" ht="{}" customHeight="1">"#,
        if header { 26 } else { lines * 17 + 9 }
    )?;
    for (i, cell) in cells.iter().enumerate() {
        let col = (b'A' + i as u8) as char;
        let style = if header {
            1
        } else if i == 3 {
            color.unwrap_or(0).min(8) + 2
        } else {
            0
        };
        write!(
            book,
            r#"<c r="{col}{n}" s="{style}" t="inlineStr"><is><t xml:space="preserve">{}</t></is></c>"#,
            encode_text(cell.as_ref())
        )?;
    }
    book.write_all(b"</row>")
}
fn workbook(file: std::fs::File, tasks: &[Task], now: NaiveDateTime) -> io::Result<()> {
    let mut z = ZipWriter::new(file);
    entry(
        &mut z,
        "[Content_Types].xml",
        r#"<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/><Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/><Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/><Override PartName="/xl/worksheets/sheet2.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/></Types>"#,
    )?;
    entry(
        &mut z,
        "_rels/.rels",
        &format!(
            r#"<Relationships xmlns="{PKG}"><Relationship Id="rId1" Type="{REL}/officeDocument" Target="xl/workbook.xml"/></Relationships>"#
        ),
    )?;
    entry(
        &mut z,
        "xl/workbook.xml",
        &format!(
            r#"<workbook xmlns="{SS}" xmlns:r="{REL}"><bookViews><workbookView activeTab="0"/></bookViews><sheets><sheet name="Задачи" sheetId="1" r:id="rId1"/><sheet name="Сводка" sheetId="2" r:id="rId2"/></sheets></workbook>"#
        ),
    )?;
    entry(
        &mut z,
        "xl/_rels/workbook.xml.rels",
        &format!(
            r#"<Relationships xmlns="{PKG}"><Relationship Id="rId1" Type="{REL}/worksheet" Target="worksheets/sheet1.xml"/><Relationship Id="rId2" Type="{REL}/worksheet" Target="worksheets/sheet2.xml"/><Relationship Id="rId3" Type="{REL}/styles" Target="styles.xml"/></Relationships>"#
        ),
    )?;
    entry(&mut z, "xl/styles.xml", &styles())?;
    begin(&mut z, 1, &[38, 15, 16, 16, 22, 26, 36, 42, 22, 22, 26])?;
    line(&mut z, 1, &HEAD, true, None)?;
    let mut months = BTreeMap::<String, (usize, usize)>::new();
    let mut count = [(0, 0); 9];
    let mut done = 0usize;
    for (i, t) in tasks.iter().enumerate() {
        line(&mut z, i + 2, &details(t, now), false, Some(t.marker))?;
        let label = date(stamp(t, t.done))
            .or_else(|| t.due())
            .map_or_else(|| "Без даты".into(), |d| d.format("%Y-%m").to_string());
        let month = months.entry(label).or_default();
        let n = usize::from(t.done);
        done += n;
        month.0 += 1;
        month.1 += n;
        let color = &mut count[t.marker.min(8) as usize];
        color.0 += 1;
        color.1 += n;
    }
    write!(
        z,
        r#"</sheetData><autoFilter ref="A1:K{}"/></worksheet>"#,
        tasks.len() + 1
    )?;
    begin(&mut z, 2, &[28, 16, 16, 16])?;
    let mut n = 1;
    let mut group = |label: &str, total: usize, done: usize, heading: bool| -> io::Result<()> {
        let values = if heading {
            vec![
                label.into(),
                "Всего".into(),
                "Готово".into(),
                "Выполнено".into(),
            ]
        } else {
            vec![
                label.into(),
                total.to_string(),
                done.to_string(),
                format!("{:.1}%", 100. * done as f64 / total.max(1) as f64),
            ]
        };
        line(&mut z, n, &values, heading, None)?;
        n += 1;
        Ok(())
    };
    group("Обзор", 0, 0, true)?;
    group("Все задачи", tasks.len(), done, false)?;
    group(
        "Важные",
        tasks.iter().filter(|t| t.important).count(),
        tasks.iter().filter(|t| t.important && t.done).count(),
        false,
    )?;
    group("По цвету", 0, 0, true)?;
    for (i, (total, n)) in count.into_iter().enumerate() {
        group(COLORS[i], total, n, false)?;
    }
    group("По месяцам", 0, 0, true)?;
    for (label, (total, n)) in months {
        group(&label, total, n, false)?;
    }
    z.write_all(b"</sheetData></worksheet>")?;
    z.finish()?.sync_all()
}
fn save(path: &Path, tasks: &[Task], now: NaiveDateTime, format: &str) -> Result<String, String> {
    let err = |e: io::Error| e.to_string();
    if !path
        .extension()
        .is_some_and(|e| e.eq_ignore_ascii_case(format))
    {
        return Err(format!("Нужен файл .{format}"));
    }
    if tasks.len() >= 1048576 {
        return Err("Слишком много строк для одного листа".into());
    }
    let mut file =
        tempfile::NamedTempFile::new_in(path.parent().ok_or("Укажите папку")?).map_err(err)?;
    if format == "xlsx" {
        workbook(file.reopen().map_err(err)?, tasks, now).map_err(err)?;
    } else {
        file.write_all(&[0xef, 0xbb, 0xbf]).map_err(err)?;
        let mut csv = csv::WriterBuilder::new()
            .terminator(csv::Terminator::CRLF)
            .from_writer(file.as_file_mut());
        csv.write_record(HEAD).map_err(|e| e.to_string())?;
        for task in tasks {
            csv.write_record(details(task, now).iter().map(|s| csv_field(s)))
                .map_err(|e| e.to_string())?;
        }
        csv.flush().map_err(err)?;
    }
    file.as_file().sync_all().map_err(err)?;
    file.persist_noclobber(path)
        .map_err(|_| "Не удалось записать файл. Выберите свободное имя")?;
    Ok(format!("Экспортировано задач — {}", tasks.len()))
}

#[test]
fn dual_sheet_and_csv_are_safe_and_filtered() {
    use std::io::Read;
    let dir = tempfile::tempdir().unwrap();
    let now = NaiveDate::from_ymd_opt(2026, 11, 16)
        .unwrap()
        .and_hms_opt(10, 30, 0)
        .unwrap();
    let a = Task {
        text: "- Текст\nПродолжение".to_owned(),
        marker: 1,
        important: true,
        notes: "=SUM(A1:A5) <&>".into(),
        date: Some("2026-11-10".into()),
        files: vec![r"C:\private\image.png".into()],
        ..Default::default()
    };
    let b = Task {
        text: "вторая".into(),
        marker: 5,
        done: true,
        completed_at: Some("2026-11-12 15:45".into()),
        date: Some("2026-11-12".into()),
        ..Default::default()
    };
    let tasks = vec![a, b];
    let filters = Export {
        range: 3,
        state: 2,
        colors: 34,
        ..Default::default()
    };
    assert_eq!(filters.select(&tasks, now.date()).unwrap().len(), 1);
    assert_eq!(
        encode_text(&format!("{}💡x", "a".repeat(32766))).len(),
        32766
    );
    assert_eq!(encode_text(&"c".repeat(40000)).len(), 32767);
    let path = dir.path().join("table.xlsx");
    save(&path, &tasks, now, "xlsx").unwrap();
    assert!(save(&path, &tasks, now, "xlsx").is_err());
    let mut workbook = zip::ZipArchive::new(std::fs::File::open(&path).unwrap()).unwrap();
    assert_eq!(workbook.len(), 7);
    let mut xml = String::new();
    workbook
        .by_name("xl/worksheets/sheet1.xml")
        .unwrap()
        .read_to_string(&mut xml)
        .unwrap();
    assert!(
        xml.contains("A1:K3")
            && xml.contains("=SUM(A1:A5) &lt;&amp;&gt;")
            && !xml.contains("<f>")
            && !xml.contains("private")
    );
    xml.clear();
    workbook
        .by_name("xl/worksheets/sheet2.xml")
        .unwrap()
        .read_to_string(&mut xml)
        .unwrap();
    assert!(xml.contains("50.0%") && xml.contains("2026-11"));
    let csv = dir.path().join("tasks.csv");
    save(&csv, &tasks, now, "csv").unwrap();
    let text = std::fs::read_to_string(&csv).unwrap();
    assert!(text.starts_with('\u{feff}') && text.contains("'=SUM") && text.contains("'- Текст"));
    if let Some(folder) = std::env::var_os("GLIDE_RUST_EXPORT_FIXTURE")
        .map(std::path::PathBuf::from)
        .filter(|p| p.is_absolute())
    {
        save(&folder.join("tasks.xlsx"), &tasks, now, "xlsx").unwrap();
        save(&folder.join("tasks.csv"), &tasks, now, "csv").unwrap();
    }
}
