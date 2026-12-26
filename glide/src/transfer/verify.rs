// SPDX-License-Identifier: GPL-3.0-only
//! Single attempt per destination. Synthetic tests do not open sockets.
pub(crate) fn publish(
    bytes: &[u8],
    headers: &str,
    mut request: impl FnMut(&str, &str, &[u8]) -> Result<Vec<u8>, String>,
) -> Result<(), String> {
    let put = format!("{headers}If-None-Match: *\r\nContent-Type: application/json\r\n");
    request("PUT", &put, bytes).map_err(|why| {
        format!(
            "{why}. Запись не подтверждена. Проверьте адрес на сервере перед повторной отправкой."
        )
    })?;
    let read = format!("{headers}Cache-Control: no-cache\r\n");
    let actual = request("GET", &read, &[]).map_err(
        |_| "Сервер принял копию, но контрольное чтение не удалось. Проверьте файл на сервере.",
    )?;
    verify(bytes, &actual)
}

pub(crate) fn verify(expected: &[u8], actual: &[u8]) -> Result<(), String> {
    if expected == actual {
        Ok(())
    } else {
        Err("Загруженная копия не прошла проверку содержимого. Не используйте её для восстановления.".into())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    const DATA: &[u8] = br#"{"name":"fixture"}"#;
    #[test]
    fn interrupted_upload_never_retries_or_verifies_an_existing_resource() {
        for reason in ["Передача прервана", "На сервере уже есть такой файл"]
        {
            let mut sent = 0;
            let result = publish(DATA, "", |method, headers, body| {
                assert_eq!(method, "PUT");
                assert_eq!(body, DATA);
                assert!(headers.contains("If-None-Match: *\r\n"));
                sent += 1;
                Err(reason.to_owned())
            });
            assert_eq!(sent, 1);
            let text = result.unwrap_err();
            assert!(text.contains(reason) && text.contains("не подтверждена"));
        }
    }
    #[test]
    fn no_success_for_missing_or_different_bytes() {
        for actual in [
            Err("Нет ответа".to_owned()),
            Ok(vec![]),
            Ok(DATA[..DATA.len() - 1].to_vec()),
            Ok(vec![b'a'; DATA.len()]),
            Ok(DATA.to_vec()),
        ] {
            let mut sent = 0;
            let result = publish(DATA, "X-Example: test\r\n", |method, headers, body| {
                sent += 1;
                assert!(headers.contains("X-Example: test\r\n"));
                match method {
                    "PUT" => {
                        assert_eq!(sent, 1);
                        assert_eq!(body, DATA);
                        Ok(Vec::new())
                    }
                    "GET" => {
                        assert_eq!(sent, 2);
                        assert!(body.is_empty());
                        assert!(!headers.contains("If-None-Match"));
                        assert!(headers.contains("Cache-Control: no-cache"));
                        actual.clone()
                    }
                    _ => panic!("unexpected method"),
                }
            });
            assert_eq!(sent, 2);
            assert_eq!(actual == Ok(DATA.to_vec()), result.is_ok());
        }
    }
}
