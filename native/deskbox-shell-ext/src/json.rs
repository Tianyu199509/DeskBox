use std::collections::BTreeMap;

/// Maximum number of array/object levels the parser descends into. Inputs are locally
/// written state and queue files, so this only bounds recursion on a corrupted or hostile
/// file: a deeper document is rejected as a whole and the caller falls back to defaults.
const MAX_CONTAINER_DEPTH: u32 = 64;

#[derive(Debug, Clone, PartialEq)]
pub enum JsonValue {
    Null,
    Bool(bool),
    Number(f64),
    Str(String),
    Array(Vec<JsonValue>),
    Object(BTreeMap<String, JsonValue>),
}

impl JsonValue {
    pub fn as_bool(&self) -> Option<bool> {
        match self {
            JsonValue::Bool(v) => Some(*v),
            _ => None,
        }
    }

    pub fn as_str(&self) -> Option<&str> {
        match self {
            JsonValue::Str(s) => Some(s.as_str()),
            _ => None,
        }
    }

    pub fn as_array(&self) -> Option<&[JsonValue]> {
        match self {
            JsonValue::Array(items) => Some(items.as_slice()),
            _ => None,
        }
    }

    pub fn as_object(&self) -> Option<&BTreeMap<String, JsonValue>> {
        match self {
            JsonValue::Object(map) => Some(map),
            _ => None,
        }
    }

    pub fn get(&self, key: &str) -> Option<&JsonValue> {
        self.as_object()?.get(key)
    }
}

pub fn parse_json(input: &str) -> Option<JsonValue> {
    let bytes = input.strip_prefix('\u{feff}').unwrap_or(input).as_bytes();
    let mut parser = Parser { bytes, pos: 0 };
    parser.skip_ws();
    // depth counts the containers already entered; the top-level container is level 1.
    let val = parser.parse_value(0)?;
    parser.skip_ws();
    if parser.pos == parser.bytes.len() {
        Some(val)
    } else {
        None
    }
}

pub fn escape_json_string(value: &str) -> String {
    let mut out = String::with_capacity(value.len() + 2);
    out.push('"');
    for ch in value.chars() {
        match ch {
            '"' => out.push_str("\\\""),
            '\\' => out.push_str("\\\\"),
            '\x08' => out.push_str("\\b"),
            '\x0c' => out.push_str("\\f"),
            '\n' => out.push_str("\\n"),
            '\r' => out.push_str("\\r"),
            '\t' => out.push_str("\\t"),
            c if (c as u32) < 0x20 => {
                use std::fmt::Write;
                let _ = write!(out, "\\u{:04x}", c as u32);
            }
            c => out.push(c),
        }
    }
    out.push('"');
    out
}

struct Parser<'a> {
    bytes: &'a [u8],
    pos: usize,
}

impl<'a> Parser<'a> {
    fn skip_ws(&mut self) {
        while self.pos < self.bytes.len() {
            match self.bytes[self.pos] {
                b' ' | b'\t' | b'\r' | b'\n' => self.pos += 1,
                _ => break,
            }
        }
    }

    fn peek(&self) -> Option<u8> {
        self.bytes.get(self.pos).copied()
    }

    fn parse_value(&mut self, depth: u32) -> Option<JsonValue> {
        self.skip_ws();
        match self.peek()? {
            b'n' => self.parse_null(),
            b't' | b'f' => self.parse_bool(),
            b'"' => self.parse_string().map(JsonValue::Str),
            b'[' if depth < MAX_CONTAINER_DEPTH => self.parse_array(depth + 1),
            b'{' if depth < MAX_CONTAINER_DEPTH => self.parse_object(depth + 1),
            // Scalars never nest; reaching here for '[' or '{' means the document is too deep.
            b'-' | b'0'..=b'9' => self.parse_number(),
            _ => None,
        }
    }

    fn parse_null(&mut self) -> Option<JsonValue> {
        if self.bytes.get(self.pos..self.pos + 4) == Some(b"null") {
            self.pos += 4;
            Some(JsonValue::Null)
        } else {
            None
        }
    }

    fn parse_bool(&mut self) -> Option<JsonValue> {
        if self.bytes.get(self.pos..self.pos + 4) == Some(b"true") {
            self.pos += 4;
            Some(JsonValue::Bool(true))
        } else if self.bytes.get(self.pos..self.pos + 5) == Some(b"false") {
            self.pos += 5;
            Some(JsonValue::Bool(false))
        } else {
            None
        }
    }

    fn parse_number(&mut self) -> Option<JsonValue> {
        let start = self.pos;
        if self.peek() == Some(b'-') {
            self.pos += 1;
        }
        let mut has_digits = false;
        while matches!(self.peek(), Some(b'0'..=b'9')) {
            self.pos += 1;
            has_digits = true;
        }
        if !has_digits {
            return None;
        }
        if self.peek() == Some(b'.') {
            self.pos += 1;
            let mut frac_digits = false;
            while matches!(self.peek(), Some(b'0'..=b'9')) {
                self.pos += 1;
                frac_digits = true;
            }
            if !frac_digits {
                return None;
            }
        }
        if matches!(self.peek(), Some(b'e' | b'E')) {
            self.pos += 1;
            if matches!(self.peek(), Some(b'+' | b'-')) {
                self.pos += 1;
            }
            let mut exp_digits = false;
            while matches!(self.peek(), Some(b'0'..=b'9')) {
                self.pos += 1;
                exp_digits = true;
            }
            if !exp_digits {
                return None;
            }
        }
        let slice = std::str::from_utf8(&self.bytes[start..self.pos]).ok()?;
        slice.parse::<f64>().ok().map(JsonValue::Number)
    }

    fn parse_hex4(&mut self) -> Option<u16> {
        let slice = self.bytes.get(self.pos..self.pos + 4)?;
        let mut value: u16 = 0;
        for &b in slice {
            let digit = match b {
                b'0'..=b'9' => (b - b'0') as u16,
                b'a'..=b'f' => (b - b'a' + 10) as u16,
                b'A'..=b'F' => (b - b'A' + 10) as u16,
                _ => return None,
            };
            value = (value << 4) | digit;
        }
        self.pos += 4;
        Some(value)
    }

    fn parse_string(&mut self) -> Option<String> {
        if self.peek()? != b'"' {
            return None;
        }
        self.pos += 1;
        let mut out = String::new();
        while self.pos < self.bytes.len() {
            let b = self.bytes[self.pos];
            if b == b'"' {
                self.pos += 1;
                return Some(out);
            }
            if b == b'\\' {
                self.pos += 1;
                let esc = *self.bytes.get(self.pos)?;
                self.pos += 1;
                match esc {
                    b'"' => out.push('"'),
                    b'\\' => out.push('\\'),
                    b'/' => out.push('/'),
                    b'b' => out.push('\x08'),
                    b'f' => out.push('\x0c'),
                    b'n' => out.push('\n'),
                    b'r' => out.push('\r'),
                    b't' => out.push('\t'),
                    b'u' => {
                        let code = self.parse_hex4()?;
                        if (0xD800..=0xDBFF).contains(&code) {
                            if self.bytes.get(self.pos..self.pos + 2) != Some(b"\\u") {
                                return None;
                            }
                            self.pos += 2;
                            let low = self.parse_hex4()?;
                            if !(0xDC00..=0xDFFF).contains(&low) {
                                return None;
                            }
                            let combined =
                                0x10000 + (((code as u32 - 0xD800) << 10) | (low as u32 - 0xDC00));
                            out.push(char::from_u32(combined)?);
                        } else if (0xDC00..=0xDFFF).contains(&code) {
                            return None;
                        } else {
                            out.push(char::from_u32(code as u32)?);
                        }
                    }
                    _ => return None,
                }
                continue;
            }
            if b < 0x20 {
                return None;
            }
            if b < 0x80 {
                out.push(b as char);
                self.pos += 1;
                continue;
            }
            let char_len = match b {
                0xC2..=0xDF => 2,
                0xE0..=0xEF => 3,
                0xF0..=0xF4 => 4,
                _ => return None,
            };
            let window = self.bytes.get(self.pos..(self.pos + char_len).min(self.bytes.len()))?;
            if window.len() != char_len {
                return None;
            }
            let decoded = std::str::from_utf8(window).ok()?;
            let ch = decoded.chars().next()?;
            out.push(ch);
            self.pos += char_len;
        }
        None
    }

    fn parse_array(&mut self, depth: u32) -> Option<JsonValue> {
        if self.peek()? != b'[' {
            return None;
        }
        self.pos += 1;
        self.skip_ws();
        let mut items = Vec::new();
        if self.peek() == Some(b']') {
            self.pos += 1;
            return Some(JsonValue::Array(items));
        }
        loop {
            items.push(self.parse_value(depth)?);
            self.skip_ws();
            match self.peek()? {
                b',' => {
                    self.pos += 1;
                    self.skip_ws();
                }
                b']' => {
                    self.pos += 1;
                    return Some(JsonValue::Array(items));
                }
                _ => return None,
            }
        }
    }

    fn parse_object(&mut self, depth: u32) -> Option<JsonValue> {
        if self.peek()? != b'{' {
            return None;
        }
        self.pos += 1;
        self.skip_ws();
        let mut map = BTreeMap::new();
        if self.peek() == Some(b'}') {
            self.pos += 1;
            return Some(JsonValue::Object(map));
        }
        loop {
            self.skip_ws();
            let key = self.parse_string()?;
            self.skip_ws();
            if self.peek()? != b':' {
                return None;
            }
            self.pos += 1;
            let val = self.parse_value(depth)?;
            map.insert(key, val);
            self.skip_ws();
            match self.peek()? {
                b',' => self.pos += 1,
                b'}' => {
                    self.pos += 1;
                    return Some(JsonValue::Object(map));
                }
                _ => return None,
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_nested_utf8_and_surrogate_pairs() {
        let raw = "\u{feff}{\"enabled\":true,\"name\":\"\\uD83D\\uDCC1 工作格\",\"paths\":[\"C:\\\\Demo\\\\a\\\"b.txt\"]}";
        let parsed = parse_json(raw).expect("valid json");
        assert_eq!(parsed.get("enabled").and_then(JsonValue::as_bool), Some(true));
        assert_eq!(parsed.get("name").and_then(JsonValue::as_str), Some("📁 工作格"));
        let arr = parsed.get("paths").and_then(JsonValue::as_array).unwrap();
        assert_eq!(arr[0].as_str(), Some("C:\\Demo\\a\"b.txt"));
    }

    #[test]
    fn escapes_control_chars_and_backslashes() {
        let escaped = escape_json_string("D:\\Work\\\"Quote\"\nLine2\x07");
        assert_eq!(escaped, "\"D:\\\\Work\\\\\\\"Quote\\\"\\nLine2\\u0007\"");
        let reparsed = parse_json(&escaped).unwrap();
        assert_eq!(reparsed.as_str(), Some("D:\\Work\\\"Quote\"\nLine2\x07"));
    }

    #[test]
    fn parses_multi_kb_ascii_and_multibyte_utf8_in_linear_time() {
        let ascii_body = "A_B-C.1234567890/path/segment_".repeat(2048); // ~60 KB ASCII
        let ascii_json = format!("{{\"payload\":\"{ascii_body}\"}}");
        let parsed_ascii = parse_json(&ascii_json).expect("valid multi-KB ASCII json");
        assert_eq!(
            parsed_ascii.get("payload").and_then(JsonValue::as_str),
            Some(ascii_body.as_str())
        );

        // Mix 2-byte ('é', 'ü'), 3-byte ('中', '…'), 4-byte ('📁', '🚀'), and ASCII
        let utf8_body = "é中📁ü…🚀收納格_DeskBox_".repeat(1024); // > 28 KB mixed UTF-8
        let utf8_json = format!("{{\"title\":\"{utf8_body}\"}}");
        let parsed_utf8 = parse_json(&utf8_json).expect("valid multi-KB UTF-8 json");
        assert_eq!(
            parsed_utf8.get("title").and_then(JsonValue::as_str),
            Some(utf8_body.as_str())
        );
    }

    #[test]
    fn parses_multiple_surrogate_pairs_and_rejects_unpaired_surrogates() {
        let raw = "\"prefix \\uD83D\\uDCC1 middle \\uD83D\\uDE80 \\u00E9 suffix\"";
        let parsed = parse_json(raw).expect("valid surrogate pairs");
        assert_eq!(parsed.as_str(), Some("prefix 📁 middle 🚀 é suffix"));

        // Unpaired high surrogate and lone low surrogate must fail cleanly.
        assert_eq!(parse_json("\"\\uD83D\""), None);
        assert_eq!(parse_json("\"\\uD83D\\u0041\""), None);
        assert_eq!(parse_json("\"\\uDC00\""), None);
    }

    #[test]
    fn enforces_container_depth_limit() {
        // depth counts entered containers with the top-level one as level 1: 64 parse, the
        // 65th is refused.
        let mut limit = "[".repeat(64);
        limit.push_str(&"]".repeat(64));
        assert!(parse_json(&limit).is_some());

        let mut too_deep = "[".repeat(65);
        too_deep.push_str(&"]".repeat(65));
        assert_eq!(parse_json(&too_deep), None);

        // Even an empty innermost container counts as a level.
        let mut too_deep_empty = "[".repeat(64);
        too_deep_empty.push_str("[]");
        too_deep_empty.push_str(&"]".repeat(64));
        assert_eq!(parse_json(&too_deep_empty), None);

        // Arrays and objects share one budget.
        let build_mixed = |levels: usize| -> String {
            let mut text = String::new();
            for level in 0..levels {
                text.push_str(if level % 2 == 0 { "[" } else { "{\"k\":" });
            }
            // An innermost object still needs a value before it can close.
            if levels % 2 == 0 {
                text.push_str("null");
            }
            for level in (0..levels).rev() {
                text.push_str(if level % 2 == 0 { "]" } else { "}" });
            }
            text
        };
        assert!(parse_json(&build_mixed(64)).is_some());
        assert_eq!(parse_json(&build_mixed(65)), None);

        // Brackets inside a string are content, not structure: no depth is consumed.
        let brackets = "[".repeat(5000);
        let quoted = format!("\"{brackets}\"");
        assert_eq!(parse_json(&quoted).and_then(|v| v.as_str().map(str::to_string)), Some(brackets));

        // A scalar at the top level has no container to count.
        assert!(parse_json(" \t\r\nnull").is_some());
    }
}
