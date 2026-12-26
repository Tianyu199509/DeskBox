//! Internal drags carry local paths, never an instruction to move the source.
use std::path::{Path, PathBuf};
pub(crate) type Key = (u8, &'static str);
#[derive(Clone)]
pub(crate) struct Origin {
    pub tab: u64,
    pub folder: PathBuf,
    pub stack: Option<Key>,
    pub files: Vec<PathBuf>,
}
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Request {
    Ignore,
    ConfirmCopyOrShortcut,
    ConfirmAdd,
    ConfirmDetach,
}
impl Origin {
    pub(crate) fn request(&self, tab: u64, folder: &Path, stack: Option<Key>) -> Request {
        use Request::*;
        let normalize = |p: &Path| p.to_string_lossy().replace('/', "\\").to_lowercase();
        let mut unique = std::collections::HashSet::new();
        if !folder.is_absolute()
            || !self.folder.is_absolute()
            || self.files.is_empty()
            || self.files.len() > 4096
        {
            return Ignore;
        }
        let dest = PathBuf::from(normalize(folder));
        for file in &self.files {
            let key = normalize(file);
            if file.parent() != Some(&self.folder)
                || file.file_name().is_none()
                || dest.starts_with(Path::new(&key))
                || !unique.insert(key)
            {
                return Ignore;
            }
        }
        if dest != Path::new(&normalize(&self.folder)) {
            return ConfirmCopyOrShortcut;
        }
        if tab == self.tab && stack == self.stack {
            return Ignore;
        }
        match stack {
            Some((_, "Вручную")) => ConfirmAdd,
            None if tab == self.tab && matches!(self.stack, Some((_, "Вручную"))) => {
                ConfirmDetach
            }
            _ => Ignore,
        }
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    fn source() -> Origin {
        let folder = std::env::temp_dir().join("исходная");
        Origin {
            tab: 1,
            stack: Some((0, "Вручную")),
            files: vec![folder.join("a.txt"), folder.join("b.txt")],
            folder,
        }
    }
    #[test]
    fn same_folder_changes_membership_only_after_confirmation() {
        let drag = source();
        assert_eq!(drag.request(1, &drag.folder, drag.stack), Request::Ignore);
        assert_eq!(
            drag.request(1, &drag.folder, Some((2, "Вручную"))),
            Request::ConfirmAdd
        );
        assert_eq!(drag.request(1, &drag.folder, None), Request::ConfirmDetach);
        assert_eq!(
            drag.request(2, &drag.folder, drag.stack),
            Request::ConfirmAdd
        );
        assert_eq!(drag.request(2, &drag.folder, None), Request::Ignore);
        assert_eq!(
            drag.request(1, &drag.folder, Some((2, "Документы"))),
            Request::Ignore
        );
    }
    #[test]
    fn across_panels_asks_for_shortcut_or_copy_only() {
        let drag = source();
        let target = std::env::temp_dir().join("приём");
        assert_eq!(
            drag.request(2, &target, None),
            Request::ConfirmCopyOrShortcut
        );
        assert_eq!(
            drag.request(2, &target, Some((1, "Вручную"))),
            Request::ConfirmCopyOrShortcut
        );
        assert_eq!(drag.files.len(), 2);
        assert!(!target.exists());
    }
    #[test]
    fn ignore_stale_mixed_duplicate_and_recursive_sources() {
        let mut drag = source();
        let target = std::env::temp_dir().join("приём");
        assert_eq!(
            drag.request(2, &drag.files[0].join("внутри"), None),
            Request::Ignore
        );
        assert_eq!(
            drag.request(2, Path::new("relative"), None),
            Request::Ignore
        );
        drag.files.push(target.join("чужой"));
        assert_eq!(drag.request(2, &target, None), Request::Ignore);
        drag.files.pop();
        drag.files.push(drag.folder.join("A.TXT"));
        assert_eq!(drag.request(2, &target, None), Request::Ignore);
        drag.files.clear();
        assert_eq!(drag.request(2, &target, None), Request::Ignore);
    }
}
