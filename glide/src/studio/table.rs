//! Native table data exchange. Imported records are literals, never expressions.
use super::{
    Result,
    graph::{field, list},
    runtime::{Env, Runtime, number, text, truth},
};
use crate::style::*;
use eframe::egui::*;
use serde_json::{Map, Value, json};
use std::{
    collections::BTreeMap,
    fs::File,
    io::{Read, Write},
    path::Path,
};

const BYTE_LIMIT: usize = 512 * 1024;
const CSV_BOM: &[u8] = &[0xef, 0xbb, 0xbf];

#[derive(Default, Clone)]
pub(super) struct Tables {
    pub order: BTreeMap<String, (String, bool)>,
    pub pages: BTreeMap<String, usize>,
    pub filters: BTreeMap<String, String>,
    pending: Option<(String, Vec<Value>)>,
    message: String,
}

fn literal(kind: &str, s: &str) -> Result<Value> {
    if s.len() > 4096 {
        return Err("В ячейке больше 4096 байт".into());
    }
    if s.is_empty() {
        return Ok(Value::Null);
    }
    match kind {
        "number" | "currency" | "percent" => {
            let val = s
                .trim()
                .replace(',', ".")
                .parse::<f64>()
                .ok()
                .filter(|v| v.is_finite() && v.abs() <= 1e12)
                .ok_or("Нужно конечное число")?;
            Ok(Value::from(val))
        }
        "checkbox" => match s.trim().to_lowercase().as_str() {
            "да" | "1" | "true" => Ok(Value::Bool(true)),
            "нет" | "0" | "false" => Ok(Value::Bool(false)),
            _ => Err("Нужно значение да или нет".into()),
        },
        _ => Ok(Value::from(s)),
    }
}

fn decode(bytes: &[u8], cols: &[Value]) -> Result<Vec<Value>> {
    if bytes.len() > BYTE_LIMIT {
        return Err("Размер CSV превышает 512 КБ".into());
    }
    let data = bytes.strip_prefix(CSV_BOM).unwrap_or(bytes);
    for delimiter in *b";,\t" {
        let mut reader = csv::ReaderBuilder::new()
            .delimiter(delimiter)
            .from_reader(data);
        let header = reader
            .headers()
            .map_err(|_| "Нужен CSV в кодировке UTF-8")?;
        if header.len() != cols.len() {
            continue;
        }
        let indices: Option<Vec<usize>> = cols
            .iter()
            .map(|c| {
                header.iter().position(|h| {
                    !h.trim().is_empty()
                        && (h.trim() == field(c, "key") || h.trim() == field(c, "header"))
                })
            })
            .collect();
        let Some(indices) = indices else { continue };
        if indices
            .iter()
            .collect::<std::collections::HashSet<_>>()
            .len()
            != cols.len()
        {
            continue;
        }
        let mut rows = Vec::new();
        for (i, data) in reader.records().enumerate() {
            if rows.len() >= 500 {
                return Err("В файле больше 500 записей".into());
            }
            let record =
                data.map_err(|_| format!("Проверьте число полей и кодировку в записи {}", i + 1))?;
            let mut row = Map::new();
            for (col, &ix) in cols.iter().zip(&indices) {
                let key = field(col, "key");
                let value = literal(field(col, "type"), &record[ix])
                    .map_err(|e| format!("Строка {}, поле {key}. {e}", i + 2))?;
                row.insert(key.to_owned(), value);
            }
            rows.push(Value::Object(row));
        }
        if rows.is_empty() {
            return Err("В файле нет строк данных".into());
        }
        return Ok(rows);
    }
    Err(format!(
        "Нужны все заголовки таблицы без лишних полей. Ожидаются {}",
        cols.iter()
            .map(|c| field(c, "key"))
            .collect::<Vec<_>>()
            .join(", ")
    ))
}

fn protected(v: &Value) -> String {
    let s = text(v);
    if v.is_string()
        && (s
            .trim_start()
            .starts_with(['=', '+', '-', '@', '＝', '＋', '－', '＠'])
            || s.starts_with(['\t', '\r', '\n']))
    {
        format!("'{s}")
    } else {
        s
    }
}
fn encode(rows: &[Value], cols: &[Value]) -> Result<Vec<u8>> {
    let mut writer = csv::WriterBuilder::new()
        .delimiter(b';')
        .terminator(csv::Terminator::CRLF)
        .from_writer(CSV_BOM.to_vec());
    writer
        .write_record(cols.iter().map(|c| protected(&c["key"])))
        .map_err(|e| e.to_string())?;
    for row in rows {
        writer
            .write_record(cols.iter().map(|c| protected(&row[field(c, "key")])))
            .map_err(|e| e.to_string())?;
    }
    writer.into_inner().map_err(|e| e.to_string())
}
fn load(path: &Path, cols: &[Value]) -> Result<Vec<Value>> {
    let file = File::open(path).map_err(|e| e.to_string())?;
    if !file.metadata().is_ok_and(|m| m.is_file()) {
        return Err("Нужен обычный CSV-файл".into());
    }
    let mut bytes = Vec::new();
    file.take((BYTE_LIMIT + 1) as u64)
        .read_to_end(&mut bytes)
        .map_err(|e| e.to_string())?;
    decode(&bytes, cols)
}
fn save(path: &Path, rows: &[Value], cols: &[Value]) -> Result<()> {
    let path = if path.extension().is_none() {
        path.with_extension("csv")
    } else {
        path.to_owned()
    };
    if !path
        .extension()
        .is_some_and(|s| s.eq_ignore_ascii_case("csv"))
    {
        return Err("Нужно расширение .csv".into());
    }
    let bytes = encode(rows, cols)?;
    let mut file = File::create_new(path).map_err(|e| {
        if e.kind() == std::io::ErrorKind::AlreadyExists {
            "Файл уже существует. Выберите новое имя.".into()
        } else {
            e.to_string()
        }
    })?;
    file.write_all(&bytes)
        .and_then(|_| file.sync_all())
        .map_err(|e| e.to_string())
}

fn append(run: &mut Runtime, doc: &Value, key: &str, items: &[Value]) -> Result<()> {
    let limit = doc["collections"][key]["maxItems"]
        .as_u64()
        .unwrap_or(200)
        .clamp(1, 500) as usize;
    let available = limit.saturating_sub(run.rows.get(key).map_or(0, Vec::len));
    if items.len() > available {
        return Err(format!(
            "В таблице осталось мест — {available}. Сократите число строк."
        ));
    }
    let mut next = run.clone();
    for item in items {
        let mut row = item.clone();
        let Some(fields) = row.as_object_mut() else {
            return Err("Нужны именованные поля".into());
        };
        next.serial = next
            .serial
            .checked_add(1)
            .ok_or("Достигнут предел записей")?;
        fields.insert("id".into(), Value::from(next.serial.to_string()));
        next.rows.entry(key.to_owned()).or_default().push(row);
    }
    if !next.within_quota() {
        return Err("После импорта данные займут больше 512 КБ".into());
    }
    *run = next;
    Ok(())
}

fn exchange(
    ui: &mut Ui,
    run: &mut Runtime,
    doc: &Value,
    id: &str,
    key: &str,
    n: &Value,
    cols: &[Value],
) {
    ui.horizontal_wrapped(|ui| {
        if n["allowImport"] != false
            && ui.button("Загрузить CSV").clicked()
            && let Some(path) = rfd::FileDialog::new()
                .add_filter("Таблица CSV", &["csv"])
                .pick_file()
        {
            run.tables.pending = None;
            match load(&path, cols) {
                Ok(rows) => run.tables.pending = Some((id.to_owned(), rows)),
                Err(e) => run.error = e,
            }
        }
        if ui
            .button("Сохранить CSV")
            .on_hover_text("Все строки этой таблицы, включая скрытые фильтром")
            .clicked()
            && let Some(path) = rfd::FileDialog::new()
                .add_filter("Таблица CSV", &["csv"])
                .set_file_name("table.csv")
                .save_file()
        {
            match save(&path, run.rows.get(key).map_or(&[], Vec::as_slice), cols) {
                Ok(()) => run.tables.message = "Таблица сохранена".into(),
                Err(e) => run.error = e,
            }
        }
    });
    if !run.tables.message.is_empty() {
        ui.horizontal_wrapped(|ui| {
            caption(ui, &run.tables.message);
            if glyph(ui, CLOSED, "Скрыть сообщение").clicked() {
                run.tables.message.clear();
            }
        });
    }
    if let Some((pending_id, rows)) = &run.tables.pending
        && pending_id == id
    {
        let count = rows.len();
        caption(ui, "Первые строки для импорта");
        for row in rows.iter().take(3) {
            let sample = cols
                .iter()
                .map(|c| text(&row[field(c, "key")]))
                .collect::<Vec<_>>()
                .join("  ·  ");
            ui.add(Label::new(sample).truncate());
        }
        let add = primary(ui, &format!("Добавить строк — {count}")).clicked();
        let cancel = ui.button("Отменить импорт").clicked();
        if add {
            let rows = rows.clone();
            match append(run, doc, key, &rows) {
                Ok(()) => {
                    run.tables.message = format!("Добавлено строк — {count}");
                    run.tables.pending = None;
                    run.error.clear();
                }
                Err(e) => run.error = e,
            }
        } else if cancel {
            run.tables.pending = None;
        }
    }
}

fn edit(ui: &mut Ui, c: &Value, value: &mut Value) -> bool {
    match field(c, "type") {
        "checkbox" => {
            let mut flag = truth(value);
            let changed = ui.checkbox(&mut flag, "").changed();
            *value = Value::Bool(flag);
            changed
        }
        "number" | "currency" | "percent" => {
            let mut x = number(value).unwrap_or_default().clamp(-1e12, 1e12);
            let changed = ui.add(DragValue::new(&mut x).range(-1e12..=1e12)).changed();
            *value = Value::from(x);
            changed
        }
        _ => {
            let mut v = text(value);
            let changed = ui
                .add(
                    TextEdit::singleline(&mut v)
                        .desired_width(140.)
                        .char_limit(1024),
                )
                .changed();
            *value = Value::from(v);
            changed
        }
    }
}

pub(super) struct Table<'a> {
    pub doc: &'a Value,
    pub node: &'a Value,
    pub id: &'a str,
    pub key: &'a str,
    pub live: bool,
}
impl Table<'_> {
    pub fn show(self, ui: &mut Ui, run: &mut Runtime, budget: &mut usize) {
        let Table {
            doc,
            node: n,
            id,
            key,
            live,
        } = self;
        let cols = list(n, "columns");
        let input = run.inputs.rows(key).is_some()
            || run.host.rows(key).is_some()
            || run.calendar.rows(key).is_some();
        if live && !input {
            exchange(ui, run, doc, id, key, n, cols);
        }
        if !input && n["allowAdd"] == true && ui.button("Добавить строку").clicked() {
            let row = Value::Object(
                cols.iter()
                    .map(|c| (field(c, "key").to_owned(), Value::Null))
                    .collect(),
            );
            if let Err(e) = append(run, doc, key, &[row]) {
                run.error = e;
            }
        }
        let mut rows = run.records(key).to_vec();
        if n["searchable"] == true {
            let filter = run.tables.filters.entry(id.to_owned()).or_default();
            if ui
                .add(
                    TextEdit::singleline(filter)
                        .hint_text("Поиск в таблице")
                        .char_limit(128),
                )
                .changed()
            {
                run.tables.pages.insert(id.to_owned(), 0);
            }
            let query = filter.trim().to_lowercase();
            if !query.is_empty() {
                rows.retain(|r| {
                    cols.iter()
                        .any(|c| text(&r[field(c, "key")]).to_lowercase().contains(&query))
                });
            }
        }
        if rows.is_empty() {
            caption(ui, "Записей пока нет");
            return;
        }
        if let Some((key, desc)) = run.tables.order.get(id) {
            rows.sort_by(|a, b| {
                let (a, b) = (&a[key], &b[key]);
                let order = match (number(a), number(b)) {
                    (Some(a), Some(b)) => a.total_cmp(&b),
                    (Some(_), None) => std::cmp::Ordering::Less,
                    (None, Some(_)) => std::cmp::Ordering::Greater,
                    _ => text(a).to_lowercase().cmp(&text(b).to_lowercase()),
                };
                if *desc { order.reverse() } else { order }
            });
        }
        let size = n["pageSize"].as_u64().unwrap_or(10).clamp(1, 30) as usize;
        let pages = rows.len().div_ceil(size);
        let page = run.tables.pages.entry(id.to_owned()).or_default();
        *page = (*page).min(pages - 1);
        if pages > 1 {
            ui.horizontal(|ui| {
                if ui.add_enabled(*page > 0, Button::new("Назад")).clicked() {
                    *page -= 1;
                }
                caption(ui, &format!("{} из {pages}", *page + 1));
                if ui
                    .add_enabled(*page + 1 < pages, Button::new("Дальше"))
                    .clicked()
                {
                    *page += 1;
                }
            });
        }
        let first = *page * size;
        ScrollArea::horizontal().id_salt(("cols",id)).show(ui,|ui|{
            Grid::new(id).striped(true).max_col_width(175.).spacing([12.,6.]).show(ui,|ui|{
                for c in cols {
                    let k=field(c,"key");
                    let heading=field(c,"header");
                    if n["sortable"]!=false{
                        let desc=run.tables.order.get(id).filter(|o|o.0==k).map(|o|o.1);
                        let mark=match desc{Some(true)=>" ↓",Some(false)=>" ↑",None=>""};
                        if ui.button(format!("{heading}{mark}")).clicked(){
                            run.tables.order.insert(id.into(),(k.into(),!desc.unwrap_or(true)));
                            run.tables.pages.insert(id.into(),0);
                        }
                    }else{caption(ui,heading);}
                }
                ui.end_row();
                for row in rows.iter().skip(first).take(size) {
                    if *budget<cols.len(){*budget=0;break;}
                    *budget-=cols.len();
                    for c in cols {
                        let k=field(c,"key");
                        let mut value=row[k].clone();
                        let env=Env{doc,item:row,value:&Value::Null};
                        if !input&&c["editable"]==true {
                            if edit(ui,c,&mut value){
                                let action=json!({"type":"collection.update","collection":key,"targetId":"${$item.id}","item":{(k):"${$value}"}});
                                if let Err(e)=run.dispatch(&Env{doc,item:row,value:&value},&action){run.error=e;}
                            }
                        }else if ui.add(Label::new(text(&value)).wrap().sense(Sense::click())).clicked()
                            && let Err(e)=run.dispatch(&env,&n["onRowClick"]){run.error=e;}
                    }
                    ui.end_row();
                }
                if cols.iter().any(|c|c.get("aggregate").is_some()){
                    for c in cols {
                        let values=rows.iter().filter_map(|r|number(&r[field(c,"key")])).collect::<Vec<_>>();
                        let result=match field(c,"aggregate"){
                            "sum"=>Some(values.iter().sum::<f64>()),
                            "avg" if !values.is_empty()=>Some(values.iter().sum::<f64>()/values.len() as f64),
                            "min"=>values.into_iter().reduce(f64::min),
                            "max"=>values.into_iter().reduce(f64::max),
                            "count"=>Some(rows.len() as f64),
                            _=>None
                        };
                        ui.colored_label(accent(ui),result.map(|x|format!("{x:.2}")).unwrap_or_default());
                    }
                    ui.end_row();
                }
            });
        });
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn csv_import_is_literal_typed_and_atomic() {
        let cols = json!([{"key":"title","header":"Статья"},{"key":"cost","type":"number","header":"Рубли"}]);
        let cols = cols.as_array().unwrap();
        let rows = decode(
            "Рубли;Статья\r\n3,50;\"${state.test};\nстрока\"\r\n".as_bytes(),
            cols,
        )
        .unwrap();
        assert_eq!(rows[0]["title"], "${state.test};\nстрока");
        assert_eq!(rows[0]["cost"], 3.5);
        assert!(decode(b"title,cost\nabc,not-a-number\n", cols).is_err());
        assert!(decode(b"title,cost\nabc,NaN\n", cols).is_err());
        let doc = json!({"collections":{"rows":{"maxItems":1}}});
        let mut run = Runtime::default();
        append(&mut run, &doc, "rows", &rows).unwrap();
        assert!(append(&mut run, &doc, "rows", &rows).is_err());
        assert_eq!(run.rows["rows"].len(), 1);
        let out = encode(&run.rows["rows"], cols).unwrap();
        assert_eq!(decode(&out, cols).unwrap(), rows);
    }
    #[test]
    fn csv_file_export_escapes_formulas_and_requires_a_new_name() {
        let temp = tempfile::tempdir().unwrap();
        let path = temp.path().join("tab.csv");
        let cols = [
            json!({"key":"text"}),
            json!({"key":"price","type":"number"}),
        ];
        let rows = [json!({"text":"  =1+1","price":-2})];
        save(&path, &rows, &cols).unwrap();
        assert!(save(&path, &rows, &cols).is_err());
        let data = load(&path, &cols).unwrap();
        assert_eq!(data[0]["text"], "'  =1+1");
        assert_eq!(data[0]["price"], -2.0);
    }
}
