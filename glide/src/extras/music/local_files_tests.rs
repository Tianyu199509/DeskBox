use super::*;
#[test]
fn paths_must_be_local_and_contain_no_stream_or_traversal() {
    for path in [
        r"\\public\share",
        r"\\?\C:\data",
        r"C:\data\..\more",
        r"D:\folder\x.lrc:meta",
        "test",
        "C:relative",
        r"F:\dest\NUL.lrc",
        r"F:\dest\folder.",
    ] {
        assert!(!local_syntax(Path::new(path)), "{path}");
    }
    assert!(local_syntax(Path::new(
        r"D:\Макеты\01. Группа - Макет.mp3.lrc"
    )));
}
#[test]
fn player_suggestions_are_bounded_without_real_folders() {
    let candidates = hints(
        Path::new(r"C:\Тест"),
        Path::new(r"C:\Местные"),
        &[PathBuf::from(r"D:\")],
    );
    assert!(
        candidates
            .iter()
            .any(|p| p.ends_with(r"QQMusicCache\QQMusicLyricNew"))
    );
    assert!(candidates.iter().any(|p| p.ends_with(r"KuGou\Lyric")));
    assert!(
        candidates
            .iter()
            .any(|p| p.ends_with(r"NetEase\CloudMusic\Cache"))
    );
    let configured = ini_hints(
        "LyricPath=D:\\Тест\nTempPath=\\\\host\\share\nDownloadPath=D:\\Другое\nOther=D:\\Не брать",
        false,
    );
    assert!(configured.contains(&PathBuf::from(r"D:\Тест")));
    assert!(configured.contains(&PathBuf::from(r"D:\Другое\Lyrics")));
    assert!(
        configured
            .iter()
            .all(|p| local_syntax(p) && !p.to_string_lossy().contains("Не брать"))
    );
}
