//! Chinese calendar, translated from DeskBox CustomWidgetHolidaySchedule.
//! Embedded source tables cover 2025–27. Later years are estimates without swaps.
use super::*;
use chrono::Days;
use std::{
    collections::BTreeMap,
    sync::{Arc, LazyLock, Mutex},
};
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct Block {
    pub name: &'static str,
    pub start: NaiveDate,
    pub end: NaiveDate,
    pub shifts: Vec<NaiveDate>,
    pub estimated: bool,
}
const NEW: &str = "Новый год";
const SPRING: &str = "Китайский Новый год";
const QING: &str = "Цинмин";
const WORK: &str = "День труда";
const BOAT: &str = "Праздник драконьих лодок";
const AUTUMN: &str = "Середина осени";
const NATIONAL: &str = "День образования КНР";
const BOTH: &str = "День образования КНР и Середина осени";

fn date(y: i32, md: u32) -> NaiveDate {
    NaiveDate::from_ymd_opt(y, md / 100, md % 100).unwrap()
}
fn year(y: i32) -> Vec<Block> {
    if !(2025..=2099).contains(&y) {
        return vec![];
    }
    let block = |s, e, n, w: &[u32]| Block {
        start: date(y, s),
        end: date(y, e),
        name: n,
        shifts: w.iter().map(|md| date(y, *md)).collect(),
        estimated: y > 2027,
    };
    match y {
        2025 => vec![
            block(101, 101, NEW, &[]),
            block(128, 204, SPRING, &[126, 208]),
            block(404, 406, QING, &[]),
            block(501, 505, WORK, &[427]),
            block(531, 602, BOAT, &[]),
            block(1001, 1008, BOTH, &[928, 1011]),
        ],
        2026 => vec![
            block(101, 103, NEW, &[104]),
            block(215, 223, SPRING, &[214, 228]),
            block(404, 406, QING, &[]),
            block(501, 505, WORK, &[509]),
            block(619, 621, BOAT, &[]),
            block(925, 927, AUTUMN, &[]),
            block(1001, 1007, NATIONAL, &[920, 1010]),
        ],
        2027 => vec![
            block(101, 103, NEW, &[]),
            block(205, 213, SPRING, &[131, 214]),
            block(403, 405, QING, &[]),
            block(501, 505, WORK, &[508]),
            block(609, 609, BOAT, &[]),
            block(915, 915, AUTUMN, &[]),
            block(1001, 1007, NATIONAL, &[926, 1009]),
        ],
        _ => {
            let qing = 400
                + (((y % 100) as f64 * 0.2422 + 4.81) as u32 - (y % 100) as u32 / 4).clamp(4, 6);
            let mut a = vec![
                block(101, 101, NEW, &[]),
                block(qing, qing, QING, &[]),
                block(501, 502, WORK, &[]),
            ];
            let mut national = block(1001, 1003, NATIONAL, &[]);
            for (from, m, d, n) in [(120, 1, 1, SPRING), (525, 5, 5, BOAT), (901, 8, 15, AUTUMN)] {
                if let Some(day) = date(y, from)
                    .iter_days()
                    .take(45)
                    .find(|day| lunar_key(*day) == Some((m, d)))
                {
                    if (national.start..=national.end).contains(&day) {
                        national.name = BOTH;
                        continue;
                    }
                    let start = if m == 1 { day - Days::new(1) } else { day };
                    let end = if m == 1 { day + Days::new(2) } else { day };
                    a.push(Block {
                        start,
                        end,
                        name: n,
                        shifts: vec![],
                        estimated: true,
                    });
                }
            }
            a.push(national);
            a.sort_by_key(|b| b.start);
            a
        }
    }
}
pub(crate) fn blocks(y: i32) -> Arc<Vec<Block>> {
    static TABLE: LazyLock<Mutex<BTreeMap<i32, Arc<Vec<Block>>>>> = LazyLock::new(Mutex::default);
    if !(2025..=2099).contains(&y) {
        return Arc::default();
    }
    TABLE
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .entry(y)
        .or_insert_with(|| Arc::new(year(y)))
        .clone()
}
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub(crate) enum Mark {
    Off,
    Shift,
}
pub(crate) fn mark(d: NaiveDate) -> Option<Mark> {
    let b = blocks(d.year());
    if b.iter().any(|h| (h.start..=h.end).contains(&d)) {
        Some(Mark::Off)
    } else if b.iter().any(|h| h.shifts.contains(&d)) {
        Some(Mark::Shift)
    } else {
        None
    }
}
pub(crate) fn next(d: NaiveDate) -> Option<Block> {
    [d.year(), d.year() + 1]
        .into_iter()
        .find_map(|y| blocks(y).iter().find(|b| b.end >= d).cloned())
}
pub(super) fn countdown(d: NaiveDate) -> Option<String> {
    let b = next(d)?;
    let n = (b.start - d).num_days();
    let left = if n <= 0 {
        format!("день {} из {}", 1 - n, 1 + (b.end - b.start).num_days())
    } else {
        format!("через {n} дн.")
    };
    Some(format!(
        "{}  ·  {left}{}",
        b.name,
        if b.estimated { " (прогноз)" } else { "" }
    ))
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn source_tables_swap_days_and_year_boundaries() {
        assert_eq!(mark(date(2026, 214)), Some(Mark::Shift));
        assert_eq!(mark(date(2026, 215)), Some(Mark::Off));
        assert_eq!(mark(date(2026, 223)), Some(Mark::Off));
        assert_eq!(mark(date(2026, 224)), None);
        assert_eq!(next(date(2026, 1229)).unwrap().start, date(2027, 101));
        assert_eq!(next(date(2025, 1008)).unwrap().name, BOTH);
        assert_eq!(
            countdown(date(2027, 213)).unwrap(),
            "Китайский Новый год  ·  день 9 из 9"
        );
        assert_eq!(mark(date(2027, 214)), Some(Mark::Shift));
        assert_eq!(next(date(2099, 1201)), None);
    }
    #[test]
    fn forecast_ranges_never_invent_shift_days() {
        for y in 2028..=2099 {
            let b = blocks(y);
            assert!((6..=7).contains(&b.len()), "{y} {b:?}");
            assert!(b.iter().all(|x| x.shifts.is_empty() && x.estimated));
            assert!(b.windows(2).all(|pair| pair[0].end < pair[1].start));
            assert_eq!(lunar_key(b[1].start + Days::new(1)), Some((1, 1)));
            assert_eq!((b[1].end - b[1].start).num_days(), 3);
        }
    }
}
