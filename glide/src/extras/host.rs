//! A deliberately small view for authorised widgets. The proof stays in the
//! host: descriptions, attachments, linked notes and editor state never leave it.
use super::{Extras, Kind, Task};
use chrono::{Local, NaiveDate, NaiveDateTime, NaiveTime};
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use std::sync::Arc;
type Result<T> = std::result::Result<T, String>;
pub(crate) type Proof = [u8; 32];
#[derive(Clone)]
pub(crate) struct View {
    pub summary: Value,
    pub tasks: Arc<Vec<Value>>,
    pub proof: Proof,
}
pub(crate) struct Undo {
    before: Vec<Task>,
    after: Proof,
}
#[derive(Clone)]
pub(crate) struct Request {
    pub proof: Proof,
    pub args: Value,
    pub op: String,
    pub label: String,
}
fn proof(tasks: &[Task]) -> Proof {
    let mut d = Sha256::new();
    for (i, task) in tasks.iter().enumerate() {
        d.update((i as u64).to_le_bytes());
        if let Ok(body) = serde_json::to_vec(task) {
            d.update(body);
        }
    }
    d.finalize().into()
}
fn priority(t: &Task) -> &'static str {
    if t.important {
        "high"
    } else if t.marker == 2 {
        "medium"
    } else {
        "normal"
    }
}
fn set_priority(t: &mut Task, p: &str) -> Result<()> {
    match p {
        "normal" => {
            t.important = false;
            t.marker = 0;
        }
        "medium" => {
            t.important = false;
            t.marker = 2;
        }
        "high" => {
            t.important = true;
            t.marker = 1;
        }
        _ => return Err("Укажите normal, medium или high".into()),
    }
    Ok(())
}
fn snapshot(tasks: &[Task], now: NaiveDateTime) -> View {
    let mut pending = 0usize;
    let mut today = 0;
    let mut overdue = 0;
    let mut done_today = 0;
    let mut important = 0;
    let mut keys: Vec<usize> = (0..tasks.len()).collect();
    let day = now.date().to_string();
    for item in tasks {
        if !item.done {
            pending += 1;
            today += usize::from(item.due() == Some(now.date()));
            overdue += usize::from(item.overdue(now));
            important += usize::from(item.important);
        } else if item
            .completed_at
            .as_ref()
            .is_some_and(|v| v.starts_with(&day))
        {
            done_today += 1;
        }
    }
    keys.sort_by_cached_key(|i| {
        let t = &tasks[*i];
        (
            t.done,
            !t.overdue(now),
            !t.important,
            t.due().is_none(),
            t.due(),
            t.clock(),
        )
    });
    let selected=keys.into_iter().take(200).map(|i|{
        let t=&tasks[i];
        let title:String=t.text.chars().take(300).collect();
        let date=t.due().map(|d|d.format("%d.%m.%Y").to_string()).unwrap_or_default();
        let label=format!("{} {}",date,t.time.as_deref().unwrap_or("")).trim().to_string();
        json!({"id":format!("task-{}",i+1),"title":title,"text":title,"done":t.done,"isCompleted":t.done,
            "important":t.important,"isImportant":t.important,"priority":priority(t),"colorName":match t.marker{1=>"red",2=>"orange",3=>"yellow",4=>"green",5=>"blue",6=>"purple",_=>""},
            "dueDate":label,"dueIso":t.date.as_deref().unwrap_or(""),"dueText":label,
            "isOverdue":t.overdue(now),"isToday":t.due()==Some(now.date()),"widgetId":"primary"})
    }).collect::<Vec<_>>();
    let next = selected.iter().find(|v| v["done"] == false);
    let done = tasks.len() - pending;
    let percent = if tasks.is_empty() {
        0
    } else {
        (100. * done as f64 / tasks.len() as f64).round() as usize
    };
    let summary = json!({"totalCount":tasks.len(),"pendingCount":pending,"completedCount":done,
        "todayPendingCount":today,"todayCompletedCount":done_today,"overdueCount":overdue,"importantPendingCount":important,
        "completionPercent":percent,"nextTaskTitle":next.and_then(|r|r["title"].as_str()).unwrap_or(""),
        "nextTaskDueText":next.and_then(|r|r["dueText"].as_str()).unwrap_or(""),
        "summary":format!("{done}/{} ({percent}%)",tasks.len())});
    View {
        summary,
        tasks: Arc::new(selected),
        proof: proof(tasks),
    }
}
fn index(v: &Value) -> Result<usize> {
    v["id"]
        .as_str()
        .and_then(|s| s.strip_prefix("task-"))
        .and_then(|s| s.parse::<usize>().ok())
        .and_then(|n| n.checked_sub(1))
        .ok_or_else(|| "Выберите задачу".into())
}
fn update(task: &mut Task, args: &Value) -> Result<()> {
    if let Some(title) = args["title"].as_str() {
        let name = title.trim();
        if name.is_empty() || name.len() > 4096 || name.contains('\0') {
            return Err("Проверьте название задачи".into());
        }
        task.text = name.into();
    }
    if let Some(priority) = args["priority"].as_str() {
        set_priority(task, priority)?;
    }
    if let Some(iso) = args["dueDate"].as_str() {
        task.date = if iso.is_empty() {
            None
        } else {
            Some(
                iso.parse::<NaiveDate>()
                    .map_err(|_| "Укажите дату ГГГГ-ММ-ДД")?
                    .to_string(),
            )
        };
        task.notified = false;
        task.snooze = None;
        task.anchor = task.due().map_or(0, |d| chrono::Datelike::day(&d));
    }
    if let Some(clock) = args["time"].as_str() {
        task.time = if clock.is_empty() {
            None
        } else {
            Some(
                NaiveTime::parse_from_str(clock, "%H:%M")
                    .map_err(|_| "Укажите время ЧЧ:ММ")?
                    .format("%H:%M")
                    .to_string(),
            )
        };
        task.snooze = None;
        task.notified = false;
    }
    Ok(())
}
impl Extras {
    pub(crate) fn widget_tasks(&self) -> Result<View> {
        if self.unreadable.is_some() {
            return Err("Журнал не загружен".into());
        }
        Ok(snapshot(&self.journal.tasks, Local::now().naive_local()))
    }
    fn apply_widget_request(&mut self, request: &Request) -> Result<()> {
        let op = request.op.as_str();
        let arg = &request.args;
        let now = Local::now().naive_local();
        match op {
            "todo.add" => {
                let title = arg["title"].as_str().ok_or("Нужно название")?;
                self.quick_add(Kind::Tasks, title)?;
                let mut rest = arg.clone();
                if let Some(map) = rest.as_object_mut() {
                    map.remove("title");
                }
                update(&mut self.journal.tasks[0], &rest)?;
            }
            "todo.clearCompleted" => self.journal.tasks.retain(|t| !t.done),
            "todo.rolloverOverdue" => {
                for task in self
                    .journal
                    .tasks
                    .iter_mut()
                    .filter(|t| !t.done && t.due().is_some_and(|d| d < now.date()))
                {
                    task.date = Some(now.date().to_string());
                    task.snooze = None;
                    task.notified = false;
                }
            }
            _ => {
                let i = index(arg)?;
                let t = self.journal.tasks.get_mut(i).ok_or("Нет такой задачи")?;
                match op {
                    "todo.toggle" => self.journal.toggle(i, now),
                    "todo.remove" => {
                        self.journal.tasks.remove(i);
                    }
                    "todo.cyclePriority" => {
                        let next = match priority(t) {
                            "normal" => "medium",
                            "medium" => "high",
                            _ => "normal",
                        };
                        set_priority(t, next)?;
                    }
                    "todo.update" => update(t, arg)?,
                    _ => return Err("Неизвестная операция со списком".into()),
                }
            }
        }
        Ok(())
    }
    pub(crate) fn commit_widget(&mut self, request: &Request) -> Result<()> {
        if self.unreadable.is_some() || request.proof != proof(&self.journal.tasks) {
            return Err("Список задач изменился. Повторите действие в виджете.".into());
        }
        if self.task_ui.editing.is_some() {
            return Err("Сначала закройте редактор задачи".into());
        }
        let original = self.journal.tasks.clone();
        if let Err(e) = self.apply_widget_request(request) {
            self.journal.tasks = original;
            return Err(e);
        }
        let after = proof(&self.journal.tasks);
        if after != request.proof {
            self.widget_undo = Some(Undo {
                before: original,
                after,
            });
            self.task_epoch = self.task_epoch.wrapping_add(1);
            self.task_ui.reset_list();
        }
        Ok(())
    }
    pub(super) fn undo_widget_changes(&mut self, ui: &mut eframe::egui::Ui) {
        if self.widget_undo.is_none() {
            return;
        }
        if self
            .widget_undo
            .as_ref()
            .is_some_and(|u| u.after != proof(&self.journal.tasks))
        {
            self.widget_undo = None;
            return;
        }
        if self.task_ui.editing.is_none()
            && ui.button("Отменить изменение из виджета").clicked()
            && let Some(undo) = self.widget_undo.take()
        {
            self.journal.tasks = undo.before;
            self.task_epoch = self.task_epoch.wrapping_add(1);
            self.task_ui.reset_list();
        }
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    fn request(e: &Extras, op: &str, args: Value) -> Request {
        Request {
            op: op.into(),
            args,
            proof: e.widget_tasks().unwrap().proof,
            label: "Тест".into(),
        }
    }
    #[test]
    fn host_task_proof_atomic_updates_and_private_fields() {
        let mut e = Extras::new(&Value::Null);
        e.quick_add(Kind::Tasks, "Начало").unwrap();
        e.journal.tasks[0].notes = "hidden-canary".into();
        let snapshot = e.widget_tasks().unwrap();
        assert!(
            !json!(snapshot.tasks.as_ref())
                .to_string()
                .contains("hidden-canary")
        );
        let op = request(&e, "todo.toggle", json!({"id":"task-1"}));
        let priority = request(&e, "todo.cyclePriority", json!({"id":"task-1"}));
        e.commit_widget(&priority).unwrap();
        assert!(e.commit_widget(&op).is_err());
        assert_eq!(e.widget_tasks().unwrap().tasks[0]["priority"], "medium");
        let invalid = request(
            &e,
            "todo.update",
            json!({"id":"task-1","title":"Другая","dueDate":"bad"}),
        );
        assert!(e.commit_widget(&invalid).is_err());
        assert_eq!(e.journal.tasks[0].text, "Начало");
        let op = request(&e, "todo.toggle", json!({"id":"task-1"}));
        e.commit_widget(&op).unwrap();
        assert!(e.journal.tasks[0].done);
        let clear = request(&e, "todo.clearCompleted", Value::Null);
        e.commit_widget(&clear).unwrap();
        assert!(e.journal.tasks.is_empty());
        assert_eq!(e.widget_undo.unwrap().before.len(), 1);
    }
}
