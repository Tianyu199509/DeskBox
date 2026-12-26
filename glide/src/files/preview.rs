//! Local, read-only preview. No associated application, HTML renderer or
//! executable content is loaded when the user presses Space.
use super::{file_size, operations};
use crate::{model::Tab, style::*};
use eframe::egui::*;
use std::{
    fs::File,
    io::Read,
    path::{Path, PathBuf},
    sync::mpsc,
};

enum Content {
    Text(String),
    Pixels(ColorImage),
    Image(TextureHandle),
}

fn read(path: &Path) -> Result<Content, String> {
    let meta = operations::local_meta(path)?;
    if meta.is_dir() {
        let entries = Tab::new(path.into()).entries()?;
        let mut summary = format!("Объектов в папке — {}\n\n", entries.len());
        for entry in entries.iter().take(150) {
            summary.push_str(&format!(
                "{}{}\n",
                entry.name,
                if entry.is_dir { "   /" } else { "" }
            ));
        }
        return Ok(Content::Text(summary));
    }
    let extension = path
        .extension()
        .unwrap_or_default()
        .to_string_lossy()
        .to_lowercase();
    if matches!(
        operations::Format::detect(path),
        Some(operations::Format::Tar | operations::Format::TarGz)
    ) {
        return operations::tarball::preview(path).map(Content::Text);
    }
    let file = File::open(path).map_err(|e| e.to_string())?;
    if extension == "zip" {
        let mut zip = zip::ZipArchive::new(file).map_err(|e| e.to_string())?;
        let mut summary = format!("Объектов в архиве — {}\n\n", zip.len());
        for i in 0..zip.len().min(150) {
            let item = zip.by_index_raw(i).map_err(|e| e.to_string())?;
            let name: String = item
                .name()
                .map_err(|e| e.to_string())?
                .chars()
                .take(240)
                .collect();
            summary.push_str(&format!("{name}    {}\n", file_size(item.size())));
        }
        return Ok(Content::Text(summary));
    }
    if matches!(
        extension.as_str(),
        "jpg" | "png" | "jpeg" | "gif" | "bmp" | "ico" | "webp"
    ) {
        if meta.len() > 48 << 20 {
            return Err("Для просмотра выберите изображение до 48 МБ".into());
        }
        let mut limits = image::Limits::default();
        limits.max_image_width = Some(8192);
        limits.max_image_height = Some(8192);
        limits.max_alloc = Some(128 << 20);
        let mut reader = image::ImageReader::new(std::io::BufReader::new(file))
            .with_guessed_format()
            .map_err(|e| e.to_string())?;
        reader.limits(limits);
        let decoded = reader
            .decode()
            .map_err(|e| format!("Не удалось прочитать изображение. {e}"))?;
        let preview = if decoded.width() > 1400 || decoded.height() > 1000 {
            decoded.thumbnail(1400, 1000)
        } else {
            decoded
        }
        .to_rgba8();
        return Ok(Content::Pixels(ColorImage::from_rgba_unmultiplied(
            [preview.width() as usize, preview.height() as usize],
            preview.as_raw(),
        )));
    }
    let mut bytes = Vec::new();
    const CAP: u64 = 64 << 10;
    file.take(CAP)
        .read_to_end(&mut bytes)
        .map_err(|e| e.to_string())?;
    let mut text = if bytes.starts_with(&[255, 254]) || bytes.starts_with(&[254, 255]) {
        let words = bytes[2..]
            .as_chunks::<2>()
            .0
            .iter()
            .map(|pair| {
                if bytes[0] == 255 {
                    u16::from_le_bytes([pair[0], pair[1]])
                } else {
                    u16::from_be_bytes([pair[0], pair[1]])
                }
            })
            .collect::<Vec<_>>();
        String::from_utf16_lossy(&words)
    } else {
        if bytes.contains(&0) {
            return Err("Просмотр этого формата недоступен".into());
        }
        let raw = bytes.strip_prefix(&[239, 187, 191]).unwrap_or(&bytes);
        match std::str::from_utf8(raw) {
            Ok(s) => s.to_owned(),
            Err(e) if e.error_len().is_none() && meta.len() > CAP => {
                String::from_utf8_lossy(raw).into_owned()
            }
            Err(_) => return Err("Текст должен быть в UTF-8 или UTF-16".into()),
        }
    };
    if meta.len() > CAP {
        text.push_str("\n\n… Показаны первые 64 КБ");
    }
    if text.is_empty() {
        text.push_str("Пустой файл");
    }
    Ok(Content::Text(text))
}

pub(super) struct Preview {
    pub path: PathBuf,
    task: mpsc::Receiver<Result<Content, String>>,
    value: Option<Content>,
}
impl Preview {
    pub fn start(ctx: &Context, path: PathBuf) -> Self {
        let (tx, task) = mpsc::channel();
        let view = ctx.viewport_id();
        let c = ctx.clone();
        let file = path.clone();
        std::thread::spawn(move || {
            let _ = tx.send(read(&file));
            c.request_repaint_of(view);
        });
        Self {
            path,
            task,
            value: None,
        }
    }
    pub fn render(&mut self, ui: &mut Ui) {
        if self.value.is_none() {
            self.value = Some(match self.task.try_recv() {
                Ok(Ok(Content::Pixels(pixels))) => Content::Image(ui.ctx().load_texture(
                    "preview",
                    pixels,
                    TextureOptions::LINEAR,
                )),
                Ok(Ok(content)) => content,
                Ok(Err(e)) => Content::Text(e),
                Err(mpsc::TryRecvError::Empty) => {
                    ui.spinner();
                    return;
                }
                Err(_) => Content::Text("Не удалось показать файл".into()),
            });
        }
        match self.value.as_ref() {
            Some(Content::Image(texture)) => {
                let room = ui.available_size().max(vec2(1., 1.));
                let size = texture.resolution_vec2();
                let scale = (room.x / size.x).min(room.y / size.y).min(1.);
                ui.centered_and_justified(|ui| {
                    ui.add(Image::new(texture).fit_to_exact_size(size * scale))
                });
            }
            Some(Content::Text(text)) => {
                ScrollArea::vertical()
                    .id_salt(("preview", &self.path))
                    .show(ui, |ui| {
                        ui.add(
                            Label::new(RichText::new(text).font(FontId::proportional(14.)))
                                .wrap()
                                .selectable(true),
                        );
                    });
            }
            _ => {
                caption(ui, "Открываю…");
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn text_images_and_binary_are_previewed_without_execution() {
        let dir = tempfile::tempdir().unwrap();
        let text = dir.path().join("review.cmd");
        std::fs::write(&text, [255, 254, 0x2f, 0x04]).unwrap();
        assert!(matches!(read(&text),Ok(Content::Text(s)) if s=="Я"));
        std::fs::write(&text, b"\x00binary").unwrap();
        assert!(read(&text).is_err());
        let image = dir.path().join("image.png");
        image::RgbaImage::new(8, 16).save(&image).unwrap();
        assert!(matches!(read(&image),Ok(Content::Pixels(im)) if im.resolution()==[8,16]));
        assert!(matches!(read(dir.path()),Ok(Content::Text(s)) if s.contains("review.cmd")));
    }
}
