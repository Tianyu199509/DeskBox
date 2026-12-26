//! Arithmetic subset of DeskBox SearchCalculatorEvaluator, GPL-3.0-only.
//! The parser only accepts numbers, arithmetic, parentheses and the previous result.
pub fn evaluate(raw: &str, answer: Option<f64>) -> Option<(f64, String)> {
    let raw = raw.trim();
    if raw.is_empty() || raw.len() > 512 || raw.chars().count() > 160 {
        return None;
    }
    let explicit = raw.starts_with(['=', '＝']);
    let mut s = String::new();
    for c in raw.chars().skip(usize::from(explicit)) {
        s.push(match c {
            '×' | '·' | '＊' => '*',
            '÷' | '／' => '/',
            '−' | '–' | '－' => '-',
            '＋' => '+',
            '％' => '%',
            ',' | '．' => '.',
            '０'..='９' => (b'0' + (c as u32 - 0xff10) as u8) as char,
            ' ' | '\t' | '\u{00a0}' | '\u{202f}' => continue,
            _ if c.is_ascii() => c.to_ascii_lowercase(),
            _ => return None,
        });
    }
    if !explicit
        && ['-', '/', '.'].into_iter().any(|sep| {
            let parts: Vec<_> = s.split(sep).collect();
            parts.len() == 3
                && parts
                    .iter()
                    .all(|p| !p.is_empty() && p.bytes().all(|b| b.is_ascii_digit()))
                && (parts[0].len() == 4 || parts[2].len() == 4)
        })
    {
        return None;
    }
    let mut p = Parser {
        rest: &s,
        answer,
        op: false,
    };
    let value = p.expr(0, 0)?;
    if !p.rest.is_empty() || !value.is_finite() || !(explicit || p.op || s.contains("ans")) {
        return None;
    }
    let out = if value.abs() >= 1e14 || value != 0. && value.abs() < 1e-9 {
        format!("{value:.10e}")
    } else if value == 0. {
        "0".into()
    } else {
        format!("{value:.10}")
            .trim_end_matches('0')
            .trim_end_matches('.')
            .to_owned()
    };
    Some((value, out.replace('.', ",")))
}
struct Parser<'a> {
    rest: &'a str,
    answer: Option<f64>,
    op: bool,
}
impl Parser<'_> {
    fn eat(&mut self, token: &str) -> bool {
        if let Some(tail) = self.rest.strip_prefix(token) {
            self.rest = tail;
            true
        } else {
            false
        }
    }
    fn expr(&mut self, level: u8, depth: u8) -> Option<f64> {
        if depth > 32 {
            return None;
        }
        let mut a = if self.eat("(") {
            let r = self.expr(0, depth + 1)?;
            self.eat(")").then_some(r)?
        } else if self.eat("-") {
            -self.expr(5, depth + 1)?
        } else if self.eat("+") {
            self.expr(5, depth + 1)?
        } else if self.eat("ans") {
            self.answer?
        } else {
            let end = self
                .rest
                .bytes()
                .take_while(|c| c.is_ascii_digit() || *c == b'.')
                .count();
            let (n, tail) = self.rest.split_at(end);
            self.rest = tail;
            n.parse::<f64>().ok()?
        };
        while let Some(c) = self.rest.as_bytes().first().copied() {
            let (l, r) = match c {
                b'+' | b'-' => (1, 2),
                b'*' | b'/' => (3, 4),
                b'^' => (5, 5),
                b'%' => (7, 8),
                _ => break,
            };
            if l < level {
                break;
            }
            self.rest = &self.rest[1..];
            self.op = true;
            if c == b'%' {
                a /= 100.;
                continue;
            }
            let b = self.expr(r, depth + 1)?;
            a = match c {
                b'+' => a + b,
                b'-' => a - b,
                b'*' => a * b,
                b'/' => a / b,
                _ => a.powf(b),
            };
            if !a.is_finite() {
                return None;
            }
        }
        Some(a)
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn russian_arithmetic() {
        for (s, want) in [
            ("200*15%", "30"),
            (" (1920−660)÷2", "630"),
            ("2^3^2", "512"),
            ("=2,5 × ４", "10"),
            ("ans-5", "-2"),
            ("−2^2", "-4"),
            ("=0,1+0,2", "0,3"),
        ] {
            assert_eq!(evaluate(s, Some(3.)).unwrap().1, want, "{s}");
        }
    }
    #[test]
    fn no_code_or_dates() {
        for s in [
            "2026-08-12",
            "4/0",
            "1;2",
            "1+",
            "=ans",
            "0^(-1)",
            "2026",
            "12.03.2025",
            "1.1.1",
            &"(".repeat(40),
        ] {
            assert!(evaluate(s, None).is_none(), "{s}");
        }
    }
}
