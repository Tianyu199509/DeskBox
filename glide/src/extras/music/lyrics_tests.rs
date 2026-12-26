use super::*;
#[test]
fn bilingual_and_enhanced_timing() {
    let l = Lyrics::parse(
        "\u{feff}[00:01,25][tr]Перевод\n[00:01.25]<00:01.26>Тест\n[00:01.26][roma]Пропуск\n[00:02:50]Далее\n[00:02.52]//",
    );
    assert_eq!(l.current(1249), None);
    assert_eq!(l.current(1250), Some("Тест\nПеревод"));
    assert_eq!(l.current(2521), Some("Далее"));
}
#[test]
fn positive_file_offset_delays_negative_advances() {
    for (off, at) in [("+250", 1250), ("-250", 750)] {
        let l = Lyrics::parse(&format!("[offset:{off}]\n[00:01.00]Тест"));
        assert_eq!(l.current(at - 1), None);
        assert_eq!(l.current(at), Some("Тест"));
    }
}
#[test]
fn millisecond_tags_and_hour_stamps() {
    let l = Lyrics::parse("[1200,300](1200,300,0)Тест (раз)\n[01:02:03.4]Час");
    assert_eq!(l.current(1200), Some("Тест (раз)"));
    assert_eq!(l.current(3723400), Some("Час"));
}
#[test]
fn subtitle_end_is_exclusive() {
    let l = Lyrics::parse("1\r\n00:00:01,500 --> 00:00:02,800\r\nПример\r\nСтрока\r\n\r\n");
    assert_eq!(l.current(1499), None);
    assert_eq!(l.current(1500), Some("Пример\nСтрока"));
    assert_eq!(l.current(2800), None);
}
#[test]
fn offset_adjustment_seek_and_invalid_input() {
    let mut l = Lyrics::parse("[length:02:30]\n[00:02.30]Пример");
    l.adjust = 200;
    assert_eq!(l.duration, Some(150_000));
    assert_eq!(l.current(2499), None);
    assert_eq!(l.current(2500), Some("Пример"));
    assert_eq!(l.start(0), 2500);
    assert!(Lyrics::parse("[99999999999999999999:00.99]Неверно").error);
    assert!(Lyrics::parse("[00:00.01]x\n".repeat(8100).as_str()).error);
}

#[test]
fn timestamp_limits_and_adjacent_subtitles() {
    let lines =
        Lyrics::parse("00:00:00,000 --> 00:00:01,000\nОдин\n\n00:00:01,000 --> 00:00:02,000\nДва");
    assert_eq!(lines.current(999), Some("Один"));
    assert_eq!(lines.current(1000), Some("Два"));
    assert_eq!(lines.current(2000), None);
    assert!(Lyrics::parse(&format!("{}Тест", "[00:02.30]".repeat(33))).error);
    assert!(Lyrics::parse(&"x".repeat(512 * 1024 + 1)).error);
}

#[test]
fn vtt_strips_markup_preserving_cue_end_and_entities() {
    let doc = Lyrics::parse(
        "WEBVTT\n\nномер\n00:01.100 --> 00:02.050 align:start\n<v Голос><i>Тест &amp; знак</i>\n\n",
    );
    assert_eq!(doc.current(1100), Some("Тест & знак"));
    assert_eq!(doc.current(2050), None);
}
#[test]
fn ttml_handles_spans_fractional_time_and_translation_role() {
    let doc = Lyrics::parse(
        r#"<tt xmlns:ttm="urn:metadata"><body><div>
        <p begin="00:00:01.125" end="2.5s"><span>Секция </span><span>12</span>
        <span ttm:role="x-translation">Перевод</span><span ttm:role="x-roman">Не показывать</span></p>
        <p begin="3100ms" dur="0.5s">Точка</p></div></body></tt>"#,
    );
    assert_eq!(doc.current(1124), None);
    assert_eq!(doc.current(1125), Some("Секция 12\nПеревод"));
    assert_eq!(doc.current(2500), None);
    assert_eq!(doc.current(3100), Some("Точка"));
    assert_eq!(doc.current(3600), None);
}
#[test]
fn json_prefers_timed_words_and_pairs_their_translation() {
    let doc = Lyrics::parse(
        r#"{"lrc":{"lyric":"[00:01]Иное"},"yrc":{"lyric":"[1000,200](1000,100,0)Тест"},"ytlrc":{"lyric":"[00:01.15]Пояснение"},"tlyric":{"lyric":"[00:01]Другой текст"}}"#,
    );
    assert_eq!(doc.current(1000), Some("Тест\nПояснение"));
    let json_line = Lyrics::parse(
        "{\"t\": 200, \"c\":[{\"tx\":\"Тест \"},{\"tx\":\"два\"}]}\n[00:01.20]Пример",
    );
    assert_eq!(json_line.current(200), Some("Тест два"));
    assert_eq!(json_line.current(1200), Some("Пример"));
}
#[test]
fn plain_xml_attributes_allow_line_breaks_and_multiple_roles() {
    let doc = Lyrics::parse(
        r#"<QrcInfos><Lyric_1 LyricContent="[100,100]Секция(100,100)&#10;[300,100]Тест"/><Lyric_2 LyricContent="[100,100]Первый"/></QrcInfos>"#,
    );
    assert_eq!(doc.current(100), Some("Секция\nПервый"));
    assert_eq!(doc.current(300), Some("Тест"));
}

#[test]
fn utf16_and_utf8_bom_decode_and_binary_input_fails_closed() {
    let data = "[00:02.75]Заглушка";
    let mut little = vec![0xff, 0xfe];
    little.extend(data.encode_utf16().flat_map(u16::to_le_bytes));
    let mut big = vec![0xfe, 0xff];
    big.extend(data.encode_utf16().flat_map(u16::to_be_bytes));
    let mut utf8 = vec![0xef, 0xbb, 0xbf];
    utf8.extend_from_slice(data.as_bytes());
    for bytes in [little, big, utf8] {
        assert_eq!(Lyrics::from_bytes(&bytes).current(2750), Some("Заглушка"));
    }
    for bytes in [
        b"krc1[0,50]x".as_slice(),
        b"\xff\xfe\x00",
        b"\x00[00:01]x",
        b"\xff\xff",
    ] {
        assert!(Lyrics::from_bytes(bytes).error);
    }
}
#[test]
fn companion_merge_offsets_nearest_not_reused_and_not_overwritten() {
    let mut p = Lyrics::parse("[00:01]А\n[00:01.40]Б\n[00:03]В\n[00:03][tr]Уже есть\n[00:04]Г");
    let t = Lyrics::parse("[offset:100]\n[00:01.23]Два\n[00:03]Старый\n[00:04.35]Граница");
    p.merge(&t);
    assert_eq!(p.current(1000), Some("А"));
    assert_eq!(p.current(1400), Some("Б\nДва"));
    assert_eq!(p.current(3000), Some("В\nУже есть"));
    assert_eq!(p.current(4000), Some("Г\nГраница"));
}
#[test]
fn no_external_xml_or_recursive_payloads_and_instrumental_is_explicit() {
    assert!(Lyrics::parse("<!DOCTYPE tt [<!ENTITY a 'А'>]><tt><p begin='1s'>&a;</p></tt>").error);
    assert!(Lyrics::parse(r#"{"lrc":{"lyric":"{\"noLyric\":true}"}}"#).error);
    assert!(Lyrics::parse(r#"{"noLyric":true}"#).instrumental);
    assert!(Lyrics::parse("[00:00](Instrumental)").instrumental);
    assert!(!Lyrics::parse("[00:00]Instrumental track 3").instrumental);
}
#[test]
fn plaintext_timing_language_block_and_transliteration_skip() {
    use base64::Engine;
    let language=base64::engine::general_purpose::STANDARD.encode(
        r#"{"content":[{"type":0,"lyricContent":[["Не надо"]]},{"type":1,"lyricContent":[["Тест Б"]]}]}"#
    );
    let doc = Lyrics::parse(&format!("[language:{language}]\n[300,100]<0,10,0>Тест А"));
    assert_eq!(doc.current(300), Some("Тест А\nТест Б"));
}

#[test]
fn no_end_on_previous_ttml_cue_does_not_hide_the_next_end() {
    let d = Lyrics::parse("<tt><p begin='1s'>Строка</p><p begin='2s' end='3s'>Ещё</p></tt>");
    assert_eq!(d.current(1500), Some("Строка"));
    assert_eq!(d.current(2600), Some("Ещё"));
    assert_eq!(d.current(3000), None);
}
#[test]
fn overlapping_subtitles_keep_the_newer_cue_and_ignore_style_commands() {
    let txt = "00:01.10 --> 00:03.10\n{\\an8}Текст\n\n00:02.00 --> 00:04.20\nТест";
    let d = Lyrics::parse(txt);
    assert_eq!(d.current(1100), Some("Текст"));
    assert_eq!(d.current(3200), Some("Тест"));
    assert_eq!(d.current(4200), None);
    assert!(Lyrics::parse("00:00.01 --> 00:00.90\n<i></i>").error);
}
#[test]
fn bounds_for_large_documents_are_explicit() {
    let mut bytes = b"[00:01]".to_vec();
    bytes.resize(LIMIT + 1, b'x');
    assert!(Lyrics::from_bytes(&bytes).error);
    assert!(Lyrics::parse(&"{}[00:00]тест".repeat(200)).error);
}
