//! A local, read-only projection of AI usage, with no file or network access.
use super::{Result, mapping::Data};
use chrono::{Local, NaiveDate};
use serde_json::{Value, json};

use std::collections::HashMap;

const INVALID: &str = "Ожидается статистика использования или журнал Codex либо Claude.";
const BIG: &str = "Превышен лимит локальной статистики.";
const MAX_ENTRY: usize = 512 * 1024;
#[derive(Clone, Copy, Default)]
struct Metric {
    tokens: u64,
    cost: f64,
    prompt: u64,
    cached: u64,
}
impl Metric {
    fn add(&mut self, v: Self) {
        self.tokens += v.tokens;
        self.cost += v.cost;
        self.prompt += v.prompt;
        self.cached += v.cached;
    }
    fn active(self) -> bool {
        self.tokens > 0 || self.cost > 0.0005
    }
    fn tone(self, avg: f64, cost: f64) -> &'static str {
        if !self.active() {
            "subtle"
        } else if self.cost >= 50. || (cost > 1. && self.cost >= 6. * cost) {
            "danger"
        } else if self.cost >= 5.
            || (cost > 0.1 && self.cost >= 2. * cost)
            || (avg >= 20000. && self.tokens as f64 >= avg * 2.2)
        {
            "warning"
        } else {
            "emerald"
        }
    }
}
#[derive(Default)]
struct Provider {
    seen: bool,
    usage: Metric,
    quota: Option<f64>,
    secondary: Option<f64>,
}
#[derive(Default)]
struct Summary {
    days: [Metric; 30],
    month: Metric,
    hit: Option<f64>,
    providers: [Provider; 2],
}

fn field<'a>(v: &'a Value, keys: &[&str]) -> Option<&'a Value> {
    v.as_object()?.iter().find_map(|(k, v)| {
        keys.iter()
            .any(|name| k.eq_ignore_ascii_case(name))
            .then_some(v)
    })
}
// 50,000 rows with four counters each bounded at 10^12 fit into u64.
fn integer(v: &Value) -> Result<u64> {
    v.as_u64()
        .filter(|&n| n <= 1_000_000_000_000)
        .ok_or_else(|| INVALID.into())
}
fn number(v: &Value, max: f64) -> Result<f64> {
    v.as_f64()
        .filter(|n| (0.0..=max).contains(n))
        .ok_or_else(|| INVALID.into())
}
fn count(v: &Value, key: &str) -> Result<u64> {
    v.get(key)
        .map(integer)
        .transpose()
        .map(Option::unwrap_or_default)
}
fn compact(n: u64) -> String {
    let (scale, label) = match n {
        1_000_000_000..=u64::MAX => (1e9, "B"),
        1_000_000..=999_999_999 => (1e6, "M"),
        1_000..=999_999 => (1e3, "K"),
        _ => return n.to_string(),
    };
    let text = format!("{:.1}", n as f64 / scale);
    format!("{}{label}", text.trim_end_matches(".0"))
}
fn usd(n: f64) -> String {
    format!("{}{:0.2}", '$', n)
}
fn date(v: &Value) -> Result<NaiveDate> {
    let raw = v.as_str().filter(|s| s.len() <= 48).ok_or(INVALID)?;
    chrono::DateTime::parse_from_rfc3339(raw)
        .map(|t| t.with_timezone(&Local).date_naive())
        .or_else(|_| raw.parse::<NaiveDate>())
        .map_err(|_| INVALID.into())
}
fn age(today: NaiveDate, day: NaiveDate) -> Option<usize> {
    usize::try_from((today - day).num_days())
        .ok()
        .filter(|&n| n < 30)
}

// Keep DeskBox 1.6.5 EstimateClaudeTurnCostUsd estimates local. A model
// label never becomes part of the projected data.
fn claude(usage: &Value, model: &str) -> Result<Metric> {
    let i = count(usage, "input_tokens")?;
    let o = count(usage, "output_tokens")?;
    let write = count(usage, "cache_creation_input_tokens")?;
    let cached = count(usage, "cache_read_input_tokens")?;
    let model = model.to_ascii_lowercase();
    let rate = if ["opus-4-5", "opus-4-6", "opus-5"]
        .iter()
        .any(|s| model.contains(s))
    {
        5.
    } else if model.contains("opus") {
        15.
    } else if model.contains("haiku-3-5") || model.contains("3-5-haiku") {
        0.8
    } else if model.contains("haiku") {
        1.
    } else {
        3.
    };
    let prompt = i + write + cached;
    Ok(Metric {
        tokens: prompt + o,
        prompt,
        cached,
        cost: rate * (i as f64 + 5. * o as f64 + 1.25 * write as f64 + 0.1 * cached as f64) / 1e6,
    })
}
#[derive(Default)]
struct Session {
    input: u64,
    cached: u64,
    output: u64,
    // Message identifiers only exist while reconciling this one document.
    turns: HashMap<String, (Option<usize>, Metric)>,
    summary: Summary,
}
impl Session {
    fn add(&mut self, id: usize, day: Option<usize>, metric: Metric) {
        let provider = &mut self.summary.providers[id];
        provider.seen = true;
        if let Some(day) = day {
            provider.usage.add(metric);
            self.summary.days[day].add(metric);
            self.summary.month.add(metric);
        }
    }
    fn ingest(&mut self, record: &Value, today: NaiveDate) -> Result<()> {
        let payload = record
            .get("payload")
            .filter(|p| p.is_object())
            .unwrap_or(record);
        let codex = payload["type"] == "token_count";
        let assistant = record["type"] == "assistant" && record["message"]["usage"].is_object();
        if !codex && !assistant {
            return Ok(());
        }
        let day = age(
            today,
            record
                .get("timestamp")
                .map(date)
                .transpose()?
                .unwrap_or(today),
        );
        if codex {
            let usage = &payload["info"]["total_token_usage"];
            let Some(input) = usage.get("input_tokens").map(integer).transpose()? else {
                return Ok(());
            };
            let cached = count(usage, "cached_input_tokens")?.min(input);
            let output = count(usage, "output_tokens")?;
            if input < self.input || output < self.output {
                (self.input, self.cached, self.output) = (0, 0, 0);
            }
            let dc = cached.saturating_sub(self.cached);
            let di = (input - self.input).saturating_sub(dc);
            let dout = output - self.output;
            (self.input, self.cached, self.output) = (input, cached, output);
            self.add(
                0,
                day,
                Metric {
                    tokens: di + dc + dout,
                    prompt: di + dc,
                    cached: dc,
                    cost: (di as f64 * 1.75 + dc as f64 * 0.175 + dout as f64 * 14.) / 1e6,
                },
            );
            let limits = payload.get("rate_limits").unwrap_or(&record["rate_limits"]);
            let provider = &mut self.summary.providers[0];
            let quota = |key: &str| {
                limits[key]
                    .get("used_percent")
                    .and_then(|v| number(v, 100.).ok())
            };
            provider.quota = quota("primary").or(provider.quota);
            provider.secondary = quota("secondary").or(provider.secondary);
        } else {
            let msg = &record["message"];
            let metric = claude(&msg["usage"], msg["model"].as_str().unwrap_or_default())?;
            if metric.tokens == 0 {
                return Ok(());
            }
            let id = msg["id"].as_str().unwrap_or_default();
            if id.is_empty() {
                self.add(1, day, metric);
            } else {
                if id.len() > 256 || self.turns.len() >= 16384 {
                    return Err(BIG.into());
                }
                let slot = self.turns.entry(id.to_owned()).or_default();
                if metric.tokens - metric.prompt >= slot.1.tokens - slot.1.prompt {
                    *slot = (day, metric);
                }
            }
        }
        Ok(())
    }
    fn finish(mut self) -> Result<Summary> {
        for (day, metric) in std::mem::take(&mut self.turns).into_values() {
            self.add(1, day, metric);
        }
        if self.summary.providers.iter().all(|p| !p.seen) {
            return Err(INVALID.into());
        }
        Ok(self.summary)
    }
}

fn aggregate(document: &Value, today: NaiveDate) -> Result<Summary> {
    let base = field(document, &["localSummary", "summary"]).unwrap_or(document);
    let mut result = Summary::default();
    let mut recognized = false;
    let tokens = |v: &Value, keys: &[&str]| field(v, keys).map(integer).transpose();
    let cost = |v: &Value, keys: &[&str]| field(v, keys).map(|item| number(item, 1e9)).transpose();
    let metric = |v: &Value| -> Result<Metric> {
        let amount = tokens(v, &["tokens", "totalTokens", "total_tokens"])?;
        let usd = cost(v, &["costUsd", "cost", "cost_usd"])?;
        if amount.is_none() && usd.is_none() {
            return Err(INVALID.into());
        }
        Ok(Metric {
            tokens: amount.unwrap_or_default(),
            cost: usd.unwrap_or_default(),
            ..Default::default()
        })
    };
    if let Some(daily) = field(base, &["last28Days", "daily28", "daily", "days"]) {
        let rows = daily.as_array().ok_or(INVALID)?;
        if rows.len() > 366 {
            return Err(BIG.into());
        }
        for row in rows {
            let d = date(field(row, &["date"]).ok_or(INVALID)?)?;
            if let Some(index) = age(today, d) {
                result.days[index].add(metric(row)?);
                recognized = true;
            }
        }
    }
    if let Some(n) = tokens(base, &["todayTokens", "today_tokens"])? {
        result.days[0].tokens = n;
        recognized = true;
    }
    if let Some(n) = cost(base, &["todayCostUsd", "todayCost", "today_cost_usd"])? {
        result.days[0].cost = n;
        recognized = true;
    }
    for row in result.days {
        result.month.add(row);
    }
    if let Some(n) = tokens(
        base,
        &[
            "last30DaysTokens",
            "monthTokens",
            "totalTokens",
            "total_tokens",
        ],
    )? {
        result.month.tokens = n;
        recognized = true;
    }
    if let Some(n) = cost(
        base,
        &["last30DaysCostUsd", "monthCost", "costUsd", "cost_usd"],
    )? {
        result.month.cost = n;
        recognized = true;
    }
    result.hit = field(base, &["cacheHitPercent"])
        .map(|v| number(v, 100.))
        .transpose()?;
    if let Some(list) = field(document, &["providers", "activeProviders"]) {
        let list = list.as_array().ok_or(INVALID)?;
        if list.len() > 64 {
            return Err(BIG.into());
        }
        for p in list {
            let id = field(p, &["id", "provider"])
                .and_then(Value::as_str)
                .unwrap_or_default();
            let index = match id.to_ascii_lowercase().as_str() {
                "codex" => 0,
                "claude" | "claude-code" => 1,
                _ => continue,
            };
            let entry = &mut result.providers[index];
            entry.usage = metric(p)?;
            entry.quota = field(p, &["percent", "usedPercent"])
                .map(|v| number(v, 100.))
                .transpose()?;
            entry.seen = true;
            if !recognized {
                result.month.add(entry.usage);
            }
        }
    }
    if !recognized && !result.providers.iter().any(|p| p.seen) {
        return Err(INVALID.into());
    }
    Ok(result)
}

impl Summary {
    fn view(self, today: NaiveDate) -> Data {
        let mut data = Data::default();
        let mut set = |key: &str, value: Value| {
            data.state.insert(format!("ai.{key}"), value);
        };
        let day = self.days[0];
        let hit = self
            .hit
            .unwrap_or_else(|| 100. * day.cached as f64 / day.prompt.max(1) as f64);
        let days = &self.days[..28];
        let active = days.iter().filter(|d| d.active()).count();
        let avg = days.iter().map(|d| d.tokens as f64).sum::<f64>() / active.max(1) as f64;
        let cost = days.iter().map(|d| d.cost).sum::<f64>() / active.max(1) as f64;
        let mut buckets = Vec::new();
        let mut trend = Vec::new();
        for (index, &item) in days.iter().enumerate().rev() {
            let date = today - chrono::Duration::days(index as i64);
            let label = date.format("%d.%m").to_string();
            let summary = format!(
                "{label} · {} токенов · {}",
                compact(item.tokens),
                usd(item.cost)
            );
            let mut row = json!({"id":date.to_string(),"date":date.to_string(),"title":label,"day":label,"dateLabel":label,
                "tone":item.tone(avg,cost),"tokens":item.tokens,"tokensFormatted":compact(item.tokens),"tokensK":item.tokens as f64/1000.,
                "cost":format!("{:.2}",item.cost),"costUsd":item.cost,"summary":summary,"tooltip":summary,"value":item.tokens});
            buckets.push(row.clone());
            if index < 14 {
                row["value"] = row["tokensK"].clone();
                trend.push(row);
            }
        }
        let mut providers = Vec::new();
        for (provider, (id, name)) in self
            .providers
            .iter()
            .zip([("codex", "Codex"), ("claude", "Claude")])
        {
            if !provider.seen {
                continue;
            }
            let amount = provider.usage;
            let pct = provider.quota.unwrap_or_default();
            let tone = if pct >= 95. {
                "danger"
            } else if pct >= 80. {
                "warning"
            } else {
                "emerald"
            };
            let details = format!(
                "30 дней · {} токенов · {}",
                compact(amount.tokens),
                usd(amount.cost)
            );
            let value = provider
                .quota
                .map_or_else(|| compact(amount.tokens), |q| format!("{q:.0}%"));
            let second = provider.secondary;
            providers.push(json!({"id":id,"name":name,"title":name,"shortName":name,"badge":"Локально","badgeText":"Локально",
                "ledgerSummary":details,"value":pct,"percent":pct,"valueText":value,"subtitle":details,"subtext":details,
                "tokens":amount.tokens,"costUsd":amount.cost,"tone":tone,"hasError":false,"isWindowQuota":provider.quota.is_some(),
                "hasDetail":second.is_some(),"hasSecondaryBar":second.is_some(),"detailLabel":"Второй лимит","detailSubtext":"",
                "detailValue":second.map_or_else(String::new,|n|format!("{n:.0}%")),"detailPercent":second.unwrap_or_default(),
                "detailTone":tone,"isSelected":providers.is_empty()}));
        }
        let focus = providers.first().cloned().unwrap_or(Value::Null);
        let pct = focus["percent"].as_f64().unwrap_or_default();
        let subtitle = format!(
            "Сегодня · {} токенов · {}",
            compact(day.tokens),
            usd(day.cost)
        );
        set("todayTokensRaw", json!(day.tokens));
        set("monthTokensRaw", json!(self.month.tokens));
        set("todayCostUsd", json!(day.cost));
        set("monthCostUsd", json!(self.month.cost));
        set("todayTokens", json!(compact(day.tokens)));
        set("tokens", json!(compact(day.tokens)));
        set("todayCost", json!(usd(day.cost)));
        set("cost", json!(usd(day.cost)));
        set("monthTokens", json!(compact(self.month.tokens)));
        set("monthCost", json!(usd(self.month.cost)));
        set("cacheHitPercent", json!(format!("{hit:.0}%")));
        set("activeDays28", json!(active));
        set(
            "daily28Summary",
            json!(format!("{subtitle} · активных дней {active}/28")),
        );
        set("hasLocalCliData", json!(true));
        set(
            "hasTodayActivity",
            json!(day.tokens > 0 || day.cost > 0.004),
        );
        set("hasActiveProviders", json!(!providers.is_empty()));
        set("activeCount", json!(providers.len()));
        set("errorCount", json!(0));
        set(
            "attentionCount",
            json!(
                providers
                    .iter()
                    .filter(|p| p["percent"].as_f64().is_some_and(|q| q >= 80.))
                    .count()
            ),
        );
        set(
            "capsuleTitle",
            json!(focus["name"].as_str().unwrap_or("Статистика ИИ")),
        );
        set("capsuleSummary", json!(subtitle));
        set("capsuleBadge", json!(compact(day.tokens)));
        set("capsuleIsWarning", json!(pct >= 80.));
        set("capsuleProgress", json!(pct));
        set(
            "statusTone",
            json!(focus["tone"].as_str().unwrap_or("subtle")),
        );
        for field in [
            "id",
            "name",
            "shortName",
            "subtext",
            "badge",
            "isWindowQuota",
            "tone",
        ] {
            set(&format!("focus.{field}"), focus[field].clone());
        }
        set("focus.value", focus["valueText"].clone());
        set("focus.progress", json!(pct));
        set("daily28", Value::Array(buckets));
        set("dailyTrend", Value::Array(trend));
        set("providers", Value::Array(providers));
        data
    }
}

pub(super) fn project(raw: &str) -> Result<Data> {
    if raw.len() > 8 * 1024 * 1024 || raw.lines().take(50001).count() > 50000 {
        return Err(BIG.into());
    }
    let raw = raw.trim_start_matches('\u{feff}').trim();
    let today = Local::now().date_naive();
    if raw.len() <= MAX_ENTRY
        && let Ok(doc) = serde_json::from_str::<Value>(raw)
        && doc.is_object()
        && !doc["message"]["usage"].is_object()
        && doc["type"] != "token_count"
        && doc["payload"]["type"] != "token_count"
    {
        return aggregate(&doc, today).map(|s| s.view(today));
    }
    let mut session = Session::default();
    for line in raw.lines().map(str::trim).filter(|s| !s.is_empty()) {
        if line.len() > MAX_ENTRY {
            return Err(BIG.into());
        }
        let Ok(doc) = serde_json::from_str::<Value>(line) else {
            continue;
        };
        session.ingest(&doc, today)?;
    }
    Ok(session.finish()?.view(today))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn codex(at: &str, input: u64, cached: u64, output: u64) -> Value {
        json!({"timestamp":at,"type":"event_msg","payload":{"type":"token_count","info":{
            "total_token_usage":{"input_tokens":input,"cached_input_tokens":cached,"output_tokens":output,"total_tokens":input+output},
            "last_token_usage":{"input_tokens":999999}
        },"rate_limits":{"primary":{"used_percent":37},"plan_type":"PRIVATE"},"secret":"PRIVATE"}})
    }
    fn lines(rows: Vec<Value>) -> String {
        rows.into_iter()
            .map(|v| v.to_string())
            .collect::<Vec<_>>()
            .join("\r\n")
    }
    fn clock(day: NaiveDate) -> String {
        day.and_hms_opt(12, 0, 0)
            .unwrap()
            .and_local_timezone(Local)
            .earliest()
            .unwrap()
            .to_rfc3339()
    }
    fn safe(data: &Data) {
        let public = serde_json::to_string(&data.state).unwrap();
        assert!(!public.contains("PRIVATE"));
        assert!(data.collection.is_none());
        assert_eq!(data.state["ai.daily28"].as_array().unwrap().len(), 28);
        assert_eq!(data.state["ai.dailyTrend"].as_array().unwrap().len(), 14);
    }
    #[test]
    fn codex_daily_deltas_resets_and_duplicate_updates() {
        let day = Local::now().date_naive();
        let today = clock(day);
        let prior = clock(day.pred_opt().unwrap());
        let data = project(&lines(vec![
            codex(&prior, 10000, 2000, 1000),
            codex(&prior, 10000, 2000, 1000),
            json!({"type":"event_msg","payload":{"type":"user_message","content":"PRIVATE"}}),
            codex(&today, 14000, 5000, 2000),
            codex(&today, 100, 75, 12),
        ]))
        .unwrap();
        safe(&data);
        let state = data.state;
        assert_eq!(state["ai.todayTokensRaw"], 5112);
        assert_eq!(state["ai.monthTokensRaw"], 16112);
        assert_eq!(state["ai.todayTokens"], "5.1K");
        assert_eq!(state["ai.cacheHitPercent"], "75%");
        assert_eq!(state["ai.daily28"][26]["tokens"], 11000);
        assert_eq!(state["ai.daily28"][27]["date"], day.to_string());
        assert_eq!(state["ai.activeDays28"], 2);
        assert_eq!(state["ai.providers"][0]["id"], "codex");
        assert_eq!(state["ai.providers"][0]["percent"], 37.0);
        assert_eq!(state["ai.activeCount"], 1);
    }
    #[test]
    fn claude_highest_output_wins_anonymous_turns_and_cache_cost() {
        let turn = |id: &str, out: u64| {
            json!({"type":"assistant","message":{"model":"claude-sonnet-PRIVATE",
            "id":id,"content":"PRIVATE","usage":{"input_tokens":1000,"output_tokens":out,
                "cache_creation_input_tokens":2000,"cache_read_input_tokens":97000}}})
        };
        let data = project(&lines(vec![
            turn("PRIVATE-id", 50),
            turn("PRIVATE-id", 500),
            turn("PRIVATE-id", 300),
            turn("", 500),
            turn("", 500),
        ]))
        .unwrap();
        safe(&data);
        let state = data.state;
        assert_eq!(state["ai.todayTokensRaw"], 301500);
        assert_eq!(state["ai.cacheHitPercent"], "97%");
        assert_eq!(state["ai.todayCost"], "$0.14");
        assert_eq!(state["ai.providers"][0]["id"], "claude");
        assert_eq!(state["ai.daily28"][27]["tone"], "emerald");
    }
    #[test]
    fn aggregate_json_only_projects_checked_numbers_and_canonical_labels() {
        let day = Local::now().date_naive().to_string();
        let v = json!({"localSummary":{"todayTokens":1200,"todayCostUsd":1.5,"last30DaysTokens":3456,
            "last30DaysCostUsd":6.75,"cacheHitPercent":40,
            "last28Days":[{"date":day,"totalTokens":1200,"costUsd":1.5,"tooltip":"PRIVATE"}]},
            "providers":[{"id":"codex","name":"PRIVATE","tokens":1000,"percent":25},{"id":"PRIVATE","tokens":200}],
            "title":"PRIVATE","apiKey":"PRIVATE","path":"PRIVATE"});
        let data = project(&serde_json::to_string_pretty(&v).unwrap()).unwrap();
        safe(&data);
        let state = data.state;
        assert_eq!(state["ai.monthTokensRaw"], 3456);
        assert_eq!(state["ai.todayTokens"], "1.2K");
        assert_eq!(state["ai.monthCost"], "$6.75");
        assert_eq!(state["ai.cacheHitPercent"], "40%");
        assert_eq!(state["ai.providers"].as_array().unwrap().len(), 1);
        assert_eq!(state["ai.daily28"][27]["tokens"], 1200);
    }
    #[test]
    fn aggregate_daily_uses_local_dates_and_limits_history() {
        let today = Local::now().date_naive();
        let rows:Vec<_>=(0..32).map(|n|json!({"date":(today-chrono::Duration::days(n)).to_string(),"tokens":100,"cost":0.5})).collect();
        let data = project(&json!({"daily28":rows,"apiKey":"PRIVATE"}).to_string()).unwrap();
        safe(&data);
        assert_eq!(data.state["ai.todayTokensRaw"], 100);
        assert_eq!(data.state["ai.monthTokensRaw"], 3000);
        assert_eq!(data.state["ai.activeDays28"], 28);
        assert_eq!(
            data.state["ai.daily28"][0]["date"],
            (today - chrono::Duration::days(27)).to_string()
        );
    }
    #[test]
    fn rejects_invalid_or_oversized_documents_without_echoing_content() {
        for input in [
            r#"{"title":"PRIVATE"}"#,
            r#"{"todayTokens":"PRIVATE"}"#,
            r#"{"todayTokens":-1}"#,
            r#"{"todayTokens":18446744073709551615}"#,
            r#"{"type":"user","message":{"usage":{"input_tokens":50}}}"#,
            r#"{"timestamp":"PRIVATE","type":"token_count","info":{"total_token_usage":{"input_tokens":1}}}"#,
        ] {
            let err = project(input).unwrap_err();
            assert!(!err.contains("PRIVATE"));
        }
        assert!(project(&" ".repeat(8 * 1024 * 1024 + 1)).is_err());
        assert!(project(&"{}\n".repeat(50_001)).is_err());
    }
}
