//! Only a local, profile-bound journal can authorize a future undo. The layout
//! and portable backups never carry file identities or recoverable plans.
use super::operations::{Receipt, Stamp};
use serde::{Serialize, de::DeserializeOwned};
use std::{
    collections::VecDeque,
    fs,
    io::Write,
    path::{Path, PathBuf},
};
use windows::{
    Win32::{
        Foundation::{HLOCAL, LocalFree},
        Security::Cryptography::{
            CRYPT_INTEGER_BLOB, CRYPTPROTECT_UI_FORBIDDEN, CryptProtectData, CryptUnprotectData,
        },
    },
    core::w,
};

type Result<T> = std::result::Result<T, String>;
const LIMIT: usize = 24 * 1024 * 1024;
type Rows = VecDeque<(Receipt, Option<Stamp>)>;

#[derive(Clone)]
pub(crate) struct Journal(PathBuf);
impl Journal {
    pub fn new(layout: &Path, file: &str) -> Self {
        Self(layout.with_file_name(file))
    }
    fn crypt(&self, data: &[u8], protect: bool) -> Result<Vec<u8>> {
        if data.len() > LIMIT {
            return Err("Слишком большой журнал".into());
        }
        let blob = |data: &[u8]| CRYPT_INTEGER_BLOB {
            cbData: data.len() as u32,
            pbData: data.as_ptr().cast_mut(),
        };
        let purpose = format!("Glide.Rust/LocalFiles/v1/{}", self.0.display());
        let input = blob(data);
        let entropy = blob(purpose.as_bytes());
        let mut output = CRYPT_INTEGER_BLOB::default();
        // SAFETY: all inputs remain valid during this synchronous call.
        // DPAPI returns a LocalAlloc buffer that we release exactly once.
        unsafe {
            if protect {
                CryptProtectData(
                    &input,
                    w!("Glide Rust"),
                    Some(&entropy),
                    None,
                    None,
                    CRYPTPROTECT_UI_FORBIDDEN,
                    &mut output,
                )
            } else {
                CryptUnprotectData(
                    &input,
                    None,
                    Some(&entropy),
                    None,
                    None,
                    CRYPTPROTECT_UI_FORBIDDEN,
                    &mut output,
                )
            }
            .map_err(|e| format!("Не удалось проверить локальный журнал. {e}"))?;
            if output.pbData.is_null() {
                return Err("Нет данных журнала".into());
            }
            let bytes = std::slice::from_raw_parts_mut(output.pbData, output.cbData as usize);
            let copy = bytes.to_vec();
            bytes.fill(0);
            let _ = LocalFree(Some(HLOCAL(output.pbData.cast())));
            Ok(copy)
        }
    }
    pub fn encode<T: Serialize>(&self, value: &T) -> Result<Vec<u8>> {
        self.crypt(&serde_json::to_vec(value).map_err(error)?, true)
    }
    pub fn decode<T: DeserializeOwned>(&self, bytes: &[u8]) -> Result<T> {
        serde_json::from_slice(&self.crypt(bytes, false)?).map_err(error)
    }
    pub fn read<T: DeserializeOwned>(&self) -> Result<Option<T>> {
        if !self.0.try_exists().map_err(error)? {
            return Ok(None);
        }
        if super::operations::local_meta(&self.0)?.len() > LIMIT as u64 {
            return Err("Превышен размер журнала".into());
        }
        self.decode(&fs::read(&self.0).map_err(error)?).map(Some)
    }
    pub fn save<T: Serialize>(&self, value: &T) -> Result<()> {
        let data = self.encode(value)?;
        if data.len() > LIMIT {
            return Err("Превышен размер журнала".into());
        }
        let folder = self.0.parent().ok_or("Не найдена папка данных")?;
        fs::create_dir_all(folder).map_err(error)?;
        let mut temp = tempfile::NamedTempFile::new_in(folder).map_err(error)?;
        temp.write_all(&data).map_err(error)?;
        temp.as_file().sync_all().map_err(error)?;
        temp.persist(&self.0).map_err(error)?;
        Ok(())
    }
    pub fn load_history(&self, history: &mut VecDeque<Receipt>) -> Result<()> {
        if let Some(rows) = self.read::<Rows>()? {
            *history = rows
                .into_iter()
                .take(200)
                .map(|(mut receipt, id)| {
                    receipt.stamp = id;
                    receipt
                })
                .collect();
        }
        Ok(())
    }
    pub fn save_history(&self, history: &VecDeque<Receipt>) -> Result<()> {
        self.save(
            &history
                .iter()
                .take(200)
                .map(|entry| (entry, entry.stamp))
                .collect::<Vec<_>>(),
        )
    }
}

fn error(e: impl std::fmt::Display) -> String {
    format!("Журнал операций недоступен. {e}")
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn local_undo_survives_restart_and_refuses_other_profiles_or_tampering() {
        let dir = tempfile::tempdir().unwrap();
        let file = dir.path().join("тест.txt");
        fs::write(&file, "тест").unwrap();
        let layout = dir.path().join("layout.json");
        let store = Journal::new(&layout, "files.dat");
        let history = VecDeque::from([Receipt::created("Копия", file.clone())]);
        store.save_history(&history).unwrap();
        let mut restored = VecDeque::new();
        store.load_history(&mut restored).unwrap();
        assert!(restored[0].can_undo());
        assert!(restored[0].undo().unwrap().is_file());
        assert!(!file.exists());
        let other = Journal::new(&layout, "other.dat");
        let mut data = fs::read(&store.0).unwrap();
        assert!(other.decode::<Rows>(&data).is_err());
        *data.last_mut().unwrap() ^= 1;
        assert!(store.decode::<Rows>(&data).is_err());
    }
}
