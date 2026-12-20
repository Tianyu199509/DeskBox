//! Last-resort WebP decode. This mode is one request per process and never
//! initializes COM, WIC, the Explorer thumbnail cache or a Shell handler.
use super::{HandleGuard, encode_bgra_as_bitmap_v5};
use image_webp::{DecodingError, WebPDecoder};
use std::{
    fs::OpenOptions,
    io::{BufReader, Seek},
    os::windows::fs::{MetadataExt, OpenOptionsExt},
    path::Path,
};
use windows::Win32::{
    Storage::FileSystem::{
        FILE_ATTRIBUTE_OFFLINE, FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS,
        FILE_ATTRIBUTE_RECALL_ON_OPEN, FILE_FLAG_OPEN_NO_RECALL,
    },
    System::{
        JobObjects::{
            AssignProcessToJobObject, CreateJobObjectW, JOB_OBJECT_LIMIT_PROCESS_MEMORY,
            JOBOBJECT_EXTENDED_LIMIT_INFORMATION, JobObjectExtendedLimitInformation,
            SetInformationJobObject,
        },
        Threading::GetCurrentProcess,
    },
};

const MAX_BYTES: u64 = 512 * 1024 * 1024;
const MAX_PIXELS: u64 = 64_000_000;
const MAX_COMMIT: usize = 768 * 1024 * 1024;

#[derive(Debug, PartialEq)]
pub(super) enum Failure {
    Invalid,
    Transient,
    Restricted,
}

impl From<std::io::Error> for Failure {
    fn from(_: std::io::Error) -> Self {
        Self::Transient
    }
}

impl From<DecodingError> for Failure {
    fn from(error: DecodingError) -> Self {
        match error {
            DecodingError::IoError(_) => Self::Transient,
            DecodingError::ImageTooLarge => Self::Restricted,
            _ => Self::Invalid,
        }
    }
}

// The decoder's allocation limit alone does not cover all internal scratch
// space. Apply the commit limit to this helper only, never its parent.
fn limit_memory() -> windows::core::Result<HandleGuard> {
    let mut limits = JOBOBJECT_EXTENDED_LIMIT_INFORMATION::default();
    limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_PROCESS_MEMORY;
    limits.ProcessMemoryLimit = MAX_COMMIT;
    // SAFETY: the unnamed job is private, the limits live through the call
    // and the only process assigned is this single-use worker.
    unsafe {
        let job = HandleGuard(CreateJobObjectW(None, None)?);
        SetInformationJobObject(
            job.0,
            JobObjectExtendedLimitInformation,
            (&raw const limits).cast(),
            size_of_val(&limits) as u32,
        )?;
        AssignProcessToJobObject(job.0, GetCurrentProcess())?;
        Ok(job)
    }
}

pub(super) fn thumbnail(path: &Path, size: i32) -> Result<Vec<u8>, Failure> {
    if !path
        .extension()
        .is_some_and(|e| e.eq_ignore_ascii_case("webp"))
    {
        return Err(Failure::Invalid);
    }
    // Some launchers already run the app in a job that disallows nesting.
    // Still serve normal photos in that case, with stricter input bounds.
    let budget = limit_memory().ok();
    let byte_limit = if budget.is_some() {
        MAX_BYTES
    } else {
        64 * 1024 * 1024
    };
    let pixel_limit = if budget.is_some() {
        MAX_PIXELS
    } else {
        16_000_000
    };
    let meta = path.metadata()?;
    let offline = FILE_ATTRIBUTE_OFFLINE.0
        | FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS.0
        | FILE_ATTRIBUTE_RECALL_ON_OPEN.0;
    if !meta.is_file() || meta.len() > byte_limit || meta.file_attributes() & offline != 0 {
        return Err(Failure::Restricted);
    }
    let file = OpenOptions::new()
        .read(true)
        .custom_flags(FILE_FLAG_OPEN_NO_RECALL.0)
        .open(path)?;
    let meta = file.metadata()?;
    if !meta.is_file() || meta.len() > byte_limit || meta.file_attributes() & offline != 0 {
        return Err(Failure::Restricted);
    }
    decode(BufReader::new(file), meta.len(), size as usize, pixel_limit)
}

fn decode<R: std::io::BufRead + Seek>(
    mut source: R,
    length: u64,
    size: usize,
    pixel_limit: u64,
) -> Result<Vec<u8>, Failure> {
    let mut header = [0; 12];
    source.read_exact(&mut header)?;
    if &header[0..4] != b"RIFF" || &header[8..12] != b"WEBP" {
        return Err(Failure::Invalid);
    }
    let declared = u64::from(u32::from_le_bytes(header[4..8].try_into().unwrap())) + 8;
    if declared > MAX_BYTES {
        return Err(Failure::Restricted);
    }
    if length < declared {
        return Err(Failure::Transient);
    }
    source.rewind()?;
    let mut decoder = WebPDecoder::new(source)?;
    let (width, height) = decoder.dimensions();
    if width == 0 || height == 0 || u64::from(width) * u64::from(height) > pixel_limit {
        return Err(Failure::Restricted);
    }
    decoder.set_memory_limit(1024 * 1024);
    let orientation = decoder
        .exif_metadata()
        .ok()
        .flatten()
        .as_deref()
        .and_then(exif_orientation)
        .unwrap_or(1);
    decoder.set_memory_limit(pixel_limit as usize * 4);
    let channels = if decoder.has_alpha() { 4 } else { 3 };
    let len = decoder.output_buffer_size().ok_or(Failure::Restricted)?;
    let mut pixels = Vec::new();
    pixels
        .try_reserve_exact(len)
        .map_err(|_| Failure::Restricted)?;
    pixels.resize(len, 0);
    // For animations read_image composites just the first frame on the canvas.
    decoder.read_image(&mut pixels)?;
    downsample(
        &pixels,
        width as usize,
        height as usize,
        channels,
        size,
        orientation,
    )
}

// WebP EXIF may carry a TIFF header directly or include the Exif prefix.
// Only read the inline SHORT orientation tag in IFD0. Ignore broken metadata.
fn exif_orientation(bytes: &[u8]) -> Option<u16> {
    let bytes = bytes.strip_prefix(b"Exif\0\0").unwrap_or(bytes);
    type TiffReaders = (fn([u8; 2]) -> u16, fn([u8; 4]) -> u32);
    let (short, offset): TiffReaders = match bytes.get(..4)? {
        b"II\x2a\0" => (u16::from_le_bytes, u32::from_le_bytes),
        b"MM\0\x2a" => (u16::from_be_bytes, u32::from_be_bytes),
        _ => return None,
    };
    let ifd = bytes.get(offset(bytes.get(4..8)?.try_into().ok()?) as usize..)?;
    let count = short(ifd.get(..2)?.try_into().ok()?);
    for tag in ifd[2..].chunks_exact(12).take(count as usize) {
        if short(tag[..2].try_into().ok()?) == 0x112
            && short(tag[2..4].try_into().ok()?) == 3
            && offset(tag[4..8].try_into().ok()?) == 1
        {
            let value = short(tag[8..10].try_into().ok()?);
            return (1..=8).contains(&value).then_some(value);
        }
    }
    None
}

// Box filter in premultiplied space, then emit straight BGRA like the WIC
// fallback. A transparent border must not bleed its RGB into visible edges.
fn downsample(
    pixels: &[u8],
    w: usize,
    h: usize,
    channels: usize,
    size: usize,
    orientation: u16,
) -> Result<Vec<u8>, Failure> {
    let longest = w.max(h);
    let scale = |n: usize| ((n * size.min(longest) + longest / 2) / longest).max(1);
    let (tw, th) = (scale(w), scale(h));
    let (out_w, out_h) = if orientation >= 5 { (th, tw) } else { (tw, th) };
    let mut output = vec![0; tw * th * 4];
    for y in 0..th {
        let (top, bottom) = (y * h / th, (y + 1) * h / th);
        for x in 0..tw {
            let (left, right) = (x * w / tw, (x + 1) * w / tw);
            let count = ((right - left) * (bottom - top)) as u64;
            let (mut r, mut g, mut b, mut a) = (0u64, 0u64, 0u64, 0u64);
            for row in top..bottom {
                let line = &pixels[(row * w + left) * channels..(row * w + right) * channels];
                for p in line.chunks_exact(channels) {
                    let alpha = if channels == 4 { u64::from(p[3]) } else { 255 };
                    r += u64::from(p[0]) * alpha;
                    g += u64::from(p[1]) * alpha;
                    b += u64::from(p[2]) * alpha;
                    a += alpha;
                }
            }
            if a == 0 {
                continue;
            }
            let (mx, my) = (tw - 1 - x, th - 1 - y);
            let (ox, oy) = match orientation {
                2 => (mx, y),
                3 => (mx, my),
                4 => (x, my),
                5 => (y, x),
                6 => (my, x),
                7 => (my, mx),
                8 => (y, mx),
                _ => (x, y),
            };
            let index = (oy * out_w + ox) * 4;
            let component = |c: u64| ((c + a / 2) / a) as u8;
            output[index..index + 4].copy_from_slice(&[
                component(b),
                component(g),
                component(r),
                ((a + count / 2) / count) as u8,
            ]);
        }
    }
    if output.chunks_exact(4).all(|p| p[3] == 0) {
        return Err(Failure::Invalid);
    }
    encode_bgra_as_bitmap_v5(out_w as i32, out_h as i32, output).map_err(|_| Failure::Invalid)
}

#[cfg(test)]
mod tests {
    use super::*;
    use image_webp::{ColorType, WebPEncoder};
    use std::io::Cursor;

    #[test]
    fn unassociated_lossless_input_preserves_shape_and_straight_alpha() {
        let mut encoded = Vec::new();
        let pixels = [200, 100, 10, 128].repeat(60 * 40);
        WebPEncoder::new(&mut encoded)
            .encode(&pixels, 60, 40, ColorType::Rgba8)
            .unwrap();
        let bmp = decode(Cursor::new(&encoded), encoded.len() as u64, 24, MAX_PIXELS).unwrap();
        assert_eq!(&bmp[0..2], b"BM");
        assert_eq!(&bmp[18..22], &24i32.to_le_bytes());
        assert_eq!(&bmp[22..26], &(-16i32).to_le_bytes());
        assert_eq!(bmp.len(), 138 + 24 * 16 * 4);
        assert_eq!(&bmp[138..142], &[10, 100, 200, 128]);
    }

    #[test]
    fn blend_before_scaling_and_do_not_fill_transparent_pixels() {
        let bmp = downsample(&[255, 0, 0, 255, 0, 0, 255, 0], 2, 1, 4, 1, 1).unwrap();
        assert_eq!(&bmp[138..], &[0, 0, 255, 128]);
        assert_eq!(
            downsample(&[255, 0, 0, 0], 1, 1, 4, 32, 1),
            Err(Failure::Invalid)
        );
    }

    #[test]
    fn orientation_handles_both_tiff_orders_and_rejects_bad_offsets() {
        assert_eq!(
            exif_orientation(b"Exif\0\0II*\0\x08\0\0\0\x01\0\x12\x01\x03\0\x01\0\0\0\x06\0\0\0"),
            Some(6)
        );
        assert_eq!(
            exif_orientation(b"MM\0*\0\0\0\x08\0\x01\x01\x12\0\x03\0\0\0\x01\0\x08\0\0"),
            Some(8)
        );
        assert_eq!(exif_orientation(b"II*\0\xff\xff\xff\xff"), None);
        let bmp = downsample(&[1, 2, 3, 4, 5, 6], 1, 2, 3, 48, 6).unwrap();
        assert_eq!(&bmp[138..], &[6, 5, 4, 255, 3, 2, 1, 255]);
    }

    #[test]
    fn distinguish_incomplete_invalid_and_excessive_riff_lengths() {
        let check = |bytes: &[u8]| decode(Cursor::new(bytes), bytes.len() as u64, 48, MAX_PIXELS);
        assert_eq!(check(b"RIFF\x60\0\0\0WEBP"), Err(Failure::Transient));
        assert_eq!(check(b"not an image"), Err(Failure::Invalid));
        assert_eq!(check(b"RIFF\xff\xff\xff\xffWEBP"), Err(Failure::Restricted));
        let mut encoded = Vec::new();
        WebPEncoder::new(&mut encoded)
            .encode(&[1, 2, 3], 1, 1, ColorType::Rgb8)
            .unwrap();
        assert_eq!(&encoded[12..16], b"VP8L");
        // VP8L stores width - 1, height - 1 in two 14-bit fields.
        encoded[21..25].copy_from_slice(&((8191u32 << 14) | 8191).to_le_bytes());
        assert_eq!(check(&encoded), Err(Failure::Restricted));
    }
}
