use std::io::{self, Read, Write};

pub const PROTOCOL_MAGIC: u32 = 0x4442_5541; // "DBUA"
pub const PROTOCOL_VERSION: u8 = 1;
pub const MAX_FRAME_PAYLOAD: usize = 256;
pub const HEADER_SIZE: usize = 8;
pub const SESSION_TOKEN_LEN: usize = 32;
pub const MAX_HOTKEY_SLOTS: usize = 3;

// Outbound commands: DeskBox.exe -> DeskBox.UIAccess.exe
// Anti-EoP Law 1: Only fixed, non-arbitrary primitives exist on the wire.
// No arbitrary virtual-key injection or text injection command is defined.
pub const CMD_SYNC_HOTKEYS: u8 = 0x01;
pub const CMD_SET_DESKTOP_DOUBLE_CLICK: u8 = 0x02;
pub const CMD_TRANSFER_FOREGROUND: u8 = 0x03;
pub const CMD_EXECUTE_PASTE_CHORD: u8 = 0x04;
pub const CMD_SHUTDOWN: u8 = 0x05;

// Handshake frames
pub const MSG_HANDSHAKE_HELLO: u8 = 0x80;
pub const MSG_HANDSHAKE_ACK: u8 = 0x81;

// Command acknowledgements: DeskBox.UIAccess.exe -> DeskBox.exe
pub const MSG_SYNC_HOTKEYS_ACK: u8 = 0x82;
pub const MSG_SET_DESKTOP_DOUBLE_CLICK_ACK: u8 = 0x83;
pub const MSG_BOOL_ACK: u8 = 0x84;

// Asynchronous events: DeskBox.UIAccess.exe -> DeskBox.exe
pub const EVT_HOTKEY_FIRED: u8 = 0xA1;
pub const EVT_DESKTOP_MOUSE_DOWN: u8 = 0xA2;

#[repr(u8)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ReservedHotkeyWireMode {
    None = 0,
    WinSpace = 1,
    AltSpace = 2,
    WindowsTap = 3,
    DoubleCtrl = 4,
    DoubleShift = 5,
    DoubleAlt = 6,
    DoubleWin = 7,
    DoubleSpace = 8,
}

impl ReservedHotkeyWireMode {
    pub fn from_u8(value: u8) -> Option<Self> {
        match value {
            0 => Some(Self::None),
            1 => Some(Self::WinSpace),
            2 => Some(Self::AltSpace),
            3 => Some(Self::WindowsTap),
            4 => Some(Self::DoubleCtrl),
            5 => Some(Self::DoubleShift),
            6 => Some(Self::DoubleAlt),
            7 => Some(Self::DoubleWin),
            8 => Some(Self::DoubleSpace),
            _ => None,
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct HotkeySlotSpec {
    pub slot: u8,
    pub enabled: bool,
    pub is_reserved: bool,
    pub reserved_mode: ReservedHotkeyWireMode,
    pub modifiers: u32,
    pub virtual_key: u32,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct HotkeySlotStatus {
    pub slot: u8,
    pub registered: bool,
    pub win32_error: u32,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum HostCommand {
    SyncHotkeys {
        request_id: u32,
        suspended_for_recording: bool,
        entries: Vec<HotkeySlotSpec>,
    },
    SetDesktopDoubleClickEnabled {
        request_id: u32,
        enabled: bool,
    },
    TransferForeground {
        request_id: u32,
        deskbox_hwnd: i64,
    },
    ExecutePasteChord {
        request_id: u32,
        target_hwnd: i64,
    },
    Shutdown {
        request_id: u32,
    },
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum HelperMessage {
    HandshakeHello {
        session_token: [u8; SESSION_TOKEN_LEN],
        helper_pid: u32,
        has_uiaccess: bool,
    },
    SyncHotkeysAck {
        request_id: u32,
        statuses: Vec<HotkeySlotStatus>,
    },
    SetDesktopDoubleClickAck {
        request_id: u32,
        active: bool,
        win32_error: u32,
    },
    BoolAck {
        request_id: u32,
        ok: bool,
        win32_error: u32,
    },
    HotkeyFired {
        slot: u8,
        is_reserved_hook: bool,
        external_foreground_hwnd: i64,
        tick: u64,
    },
    DesktopMouseDown {
        x: i32,
        y: i32,
        time: u32,
        flags: u32,
    },
}

pub fn write_raw_frame<W: Write>(writer: &mut W, kind: u8, payload: &[u8]) -> io::Result<()> {
    if payload.len() > MAX_FRAME_PAYLOAD {
        return Err(io::Error::new(
            io::ErrorKind::InvalidInput,
            "frame payload exceeds maximum allowed size",
        ));
    }

    let mut header = [0u8; HEADER_SIZE];
    header[0..4].copy_from_slice(&PROTOCOL_MAGIC.to_le_bytes());
    header[4] = PROTOCOL_VERSION;
    header[5] = kind;
    header[6..8].copy_from_slice(&(payload.len() as u16).to_le_bytes());

    writer.write_all(&header)?;
    if !payload.is_empty() {
        writer.write_all(payload)?;
    }
    writer.flush()
}

pub fn read_raw_frame<R: Read>(reader: &mut R) -> io::Result<(u8, Vec<u8>)> {
    let mut header = [0u8; HEADER_SIZE];
    reader.read_exact(&mut header)?;

    let magic = u32::from_le_bytes([header[0], header[1], header[2], header[3]]);
    if magic != PROTOCOL_MAGIC {
        return Err(io::Error::new(
            io::ErrorKind::InvalidData,
            "invalid protocol magic",
        ));
    }

    let version = header[4];
    if version != PROTOCOL_VERSION {
        return Err(io::Error::new(
            io::ErrorKind::InvalidData,
            "unsupported protocol version",
        ));
    }

    let kind = header[5];
    let payload_len = u16::from_le_bytes([header[6], header[7]]) as usize;
    if payload_len > MAX_FRAME_PAYLOAD {
        return Err(io::Error::new(
            io::ErrorKind::InvalidData,
            "oversized frame payload",
        ));
    }

    let mut payload = vec![0u8; payload_len];
    if payload_len > 0 {
        reader.read_exact(&mut payload)?;
    }

    Ok((kind, payload))
}

pub fn decode_host_command(kind: u8, payload: &[u8]) -> io::Result<HostCommand> {
    match kind {
        CMD_SYNC_HOTKEYS => {
            if payload.len() < 6 {
                return Err(io::Error::new(
                    io::ErrorKind::InvalidData,
                    "truncated SyncHotkeys payload",
                ));
            }
            let request_id = u32::from_le_bytes([payload[0], payload[1], payload[2], payload[3]]);
            let suspended = payload[4] != 0;
            let count = payload[5] as usize;
            if count > MAX_HOTKEY_SLOTS || payload.len() != 6 + count * 12 {
                return Err(io::Error::new(
                    io::ErrorKind::InvalidData,
                    "invalid SyncHotkeys entry count or length",
                ));
            }

            let mut entries = Vec::with_capacity(count);
            for i in 0..count {
                let offset = 6 + i * 12;
                let slot = payload[offset];
                if !(1..=3).contains(&slot) {
                    return Err(io::Error::new(
                        io::ErrorKind::InvalidData,
                        "invalid hotkey slot id",
                    ));
                }
                let enabled = payload[offset + 1] != 0;
                let is_reserved = payload[offset + 2] != 0;
                let reserved_mode = ReservedHotkeyWireMode::from_u8(payload[offset + 3]).ok_or_else(
                    || io::Error::new(io::ErrorKind::InvalidData, "invalid reserved hotkey mode"),
                )?;
                let modifiers = u32::from_le_bytes([
                    payload[offset + 4],
                    payload[offset + 5],
                    payload[offset + 6],
                    payload[offset + 7],
                ]);
                let virtual_key = u32::from_le_bytes([
                    payload[offset + 8],
                    payload[offset + 9],
                    payload[offset + 10],
                    payload[offset + 11],
                ]);
                entries.push(HotkeySlotSpec {
                    slot,
                    enabled,
                    is_reserved,
                    reserved_mode,
                    modifiers,
                    virtual_key,
                });
            }

            Ok(HostCommand::SyncHotkeys {
                request_id,
                suspended_for_recording: suspended,
                entries,
            })
        }
        CMD_SET_DESKTOP_DOUBLE_CLICK => {
            if payload.len() != 5 {
                return Err(io::Error::new(
                    io::ErrorKind::InvalidData,
                    "invalid SetDesktopDoubleClickEnabled payload length",
                ));
            }
            let request_id = u32::from_le_bytes([payload[0], payload[1], payload[2], payload[3]]);
            let enabled = payload[4] != 0;
            Ok(HostCommand::SetDesktopDoubleClickEnabled {
                request_id,
                enabled,
            })
        }
        CMD_TRANSFER_FOREGROUND => {
            if payload.len() != 12 {
                return Err(io::Error::new(
                    io::ErrorKind::InvalidData,
                    "invalid TransferForeground payload length",
                ));
            }
            let request_id = u32::from_le_bytes([payload[0], payload[1], payload[2], payload[3]]);
            let deskbox_hwnd = i64::from_le_bytes([
                payload[4],
                payload[5],
                payload[6],
                payload[7],
                payload[8],
                payload[9],
                payload[10],
                payload[11],
            ]);
            Ok(HostCommand::TransferForeground {
                request_id,
                deskbox_hwnd,
            })
        }
        CMD_EXECUTE_PASTE_CHORD => {
            if payload.len() != 12 {
                return Err(io::Error::new(
                    io::ErrorKind::InvalidData,
                    "invalid ExecutePasteChord payload length",
                ));
            }
            let request_id = u32::from_le_bytes([payload[0], payload[1], payload[2], payload[3]]);
            let target_hwnd = i64::from_le_bytes([
                payload[4],
                payload[5],
                payload[6],
                payload[7],
                payload[8],
                payload[9],
                payload[10],
                payload[11],
            ]);
            Ok(HostCommand::ExecutePasteChord {
                request_id,
                target_hwnd,
            })
        }
        CMD_SHUTDOWN => {
            if payload.len() != 4 {
                return Err(io::Error::new(
                    io::ErrorKind::InvalidData,
                    "invalid Shutdown payload length",
                ));
            }
            let request_id = u32::from_le_bytes([payload[0], payload[1], payload[2], payload[3]]);
            Ok(HostCommand::Shutdown { request_id })
        }
        _ => Err(io::Error::new(
            io::ErrorKind::InvalidData,
            "unknown host command kind",
        )),
    }
}

pub fn encode_host_command(command: &HostCommand) -> (u8, Vec<u8>) {
    match command {
        HostCommand::SyncHotkeys {
            request_id,
            suspended_for_recording,
            entries,
        } => {
            let mut buf = Vec::with_capacity(6 + entries.len() * 12);
            buf.extend_from_slice(&request_id.to_le_bytes());
            buf.push(u8::from(*suspended_for_recording));
            buf.push(entries.len() as u8);
            for entry in entries {
                buf.push(entry.slot);
                buf.push(u8::from(entry.enabled));
                buf.push(u8::from(entry.is_reserved));
                buf.push(entry.reserved_mode as u8);
                buf.extend_from_slice(&entry.modifiers.to_le_bytes());
                buf.extend_from_slice(&entry.virtual_key.to_le_bytes());
            }
            (CMD_SYNC_HOTKEYS, buf)
        }
        HostCommand::SetDesktopDoubleClickEnabled {
            request_id,
            enabled,
        } => {
            let mut buf = Vec::with_capacity(5);
            buf.extend_from_slice(&request_id.to_le_bytes());
            buf.push(u8::from(*enabled));
            (CMD_SET_DESKTOP_DOUBLE_CLICK, buf)
        }
        HostCommand::TransferForeground {
            request_id,
            deskbox_hwnd,
        } => {
            let mut buf = Vec::with_capacity(12);
            buf.extend_from_slice(&request_id.to_le_bytes());
            buf.extend_from_slice(&deskbox_hwnd.to_le_bytes());
            (CMD_TRANSFER_FOREGROUND, buf)
        }
        HostCommand::ExecutePasteChord {
            request_id,
            target_hwnd,
        } => {
            let mut buf = Vec::with_capacity(12);
            buf.extend_from_slice(&request_id.to_le_bytes());
            buf.extend_from_slice(&target_hwnd.to_le_bytes());
            (CMD_EXECUTE_PASTE_CHORD, buf)
        }
        HostCommand::Shutdown { request_id } => (CMD_SHUTDOWN, request_id.to_le_bytes().to_vec()),
    }
}

pub fn encode_helper_message(msg: &HelperMessage) -> (u8, Vec<u8>) {
    match msg {
        HelperMessage::HandshakeHello {
            session_token,
            helper_pid,
            has_uiaccess,
        } => {
            let mut buf = Vec::with_capacity(37);
            buf.extend_from_slice(session_token);
            buf.extend_from_slice(&helper_pid.to_le_bytes());
            buf.push(u8::from(*has_uiaccess));
            (MSG_HANDSHAKE_HELLO, buf)
        }
        HelperMessage::SyncHotkeysAck {
            request_id,
            statuses,
        } => {
            let mut buf = Vec::with_capacity(5 + statuses.len() * 6);
            buf.extend_from_slice(&request_id.to_le_bytes());
            buf.push(statuses.len() as u8);
            for status in statuses {
                buf.push(status.slot);
                buf.push(u8::from(status.registered));
                buf.extend_from_slice(&status.win32_error.to_le_bytes());
            }
            (MSG_SYNC_HOTKEYS_ACK, buf)
        }
        HelperMessage::SetDesktopDoubleClickAck {
            request_id,
            active,
            win32_error,
        } => {
            let mut buf = Vec::with_capacity(9);
            buf.extend_from_slice(&request_id.to_le_bytes());
            buf.push(u8::from(*active));
            buf.extend_from_slice(&win32_error.to_le_bytes());
            (MSG_SET_DESKTOP_DOUBLE_CLICK_ACK, buf)
        }
        HelperMessage::BoolAck {
            request_id,
            ok,
            win32_error,
        } => {
            let mut buf = Vec::with_capacity(9);
            buf.extend_from_slice(&request_id.to_le_bytes());
            buf.push(u8::from(*ok));
            buf.extend_from_slice(&win32_error.to_le_bytes());
            (MSG_BOOL_ACK, buf)
        }
        HelperMessage::HotkeyFired {
            slot,
            is_reserved_hook,
            external_foreground_hwnd,
            tick,
        } => {
            let mut buf = Vec::with_capacity(18);
            buf.push(*slot);
            buf.push(u8::from(*is_reserved_hook));
            buf.extend_from_slice(&external_foreground_hwnd.to_le_bytes());
            buf.extend_from_slice(&tick.to_le_bytes());
            (EVT_HOTKEY_FIRED, buf)
        }
        HelperMessage::DesktopMouseDown { x, y, time, flags } => {
            let mut buf = Vec::with_capacity(16);
            buf.extend_from_slice(&x.to_le_bytes());
            buf.extend_from_slice(&y.to_le_bytes());
            buf.extend_from_slice(&time.to_le_bytes());
            buf.extend_from_slice(&flags.to_le_bytes());
            (EVT_DESKTOP_MOUSE_DOWN, buf)
        }
    }
}

pub fn decode_handshake_ack(kind: u8, payload: &[u8]) -> io::Result<bool> {
    if kind != MSG_HANDSHAKE_ACK || payload.len() != 1 {
        return Err(io::Error::new(
            io::ErrorKind::InvalidData,
            "invalid HandshakeAck frame",
        ));
    }
    Ok(payload[0] == 1)
}

pub fn decode_hex_token(hex: &str) -> Option<[u8; SESSION_TOKEN_LEN]> {
    let trimmed = hex.trim();
    if trimmed.len() != SESSION_TOKEN_LEN * 2 {
        return None;
    }
    let bytes = trimmed.as_bytes();
    let mut out = [0u8; SESSION_TOKEN_LEN];
    for i in 0..SESSION_TOKEN_LEN {
        let hi = hex_nibble(bytes[i * 2])?;
        let lo = hex_nibble(bytes[i * 2 + 1])?;
        out[i] = (hi << 4) | lo;
    }
    Some(out)
}

fn hex_nibble(byte: u8) -> Option<u8> {
    match byte {
        b'0'..=b'9' => Some(byte - b'0'),
        b'a'..=b'f' => Some(byte - b'a' + 10),
        b'A'..=b'F' => Some(byte - b'A' + 10),
        _ => None,
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Cursor;

    #[test]
    fn sync_hotkeys_round_trips_all_three_slots() {
        let cmd = HostCommand::SyncHotkeys {
            request_id: 42,
            suspended_for_recording: false,
            entries: vec![
                HotkeySlotSpec {
                    slot: 1,
                    enabled: true,
                    is_reserved: false,
                    reserved_mode: ReservedHotkeyWireMode::None,
                    modifiers: 0,
                    virtual_key: 0x76, // F7
                },
                HotkeySlotSpec {
                    slot: 2,
                    enabled: true,
                    is_reserved: true,
                    reserved_mode: ReservedHotkeyWireMode::AltSpace,
                    modifiers: 0,
                    virtual_key: 0,
                },
                HotkeySlotSpec {
                    slot: 3,
                    enabled: true,
                    is_reserved: false,
                    reserved_mode: ReservedHotkeyWireMode::None,
                    modifiers: 0x0001, // MOD_ALT
                    virtual_key: 0x56, // 'V'
                },
            ],
        };

        let (kind, payload) = encode_host_command(&cmd);
        let mut wire = Vec::new();
        write_raw_frame(&mut wire, kind, &payload).unwrap();

        let mut cursor = Cursor::new(wire);
        let (decoded_kind, decoded_payload) = read_raw_frame(&mut cursor).unwrap();
        let decoded = decode_host_command(decoded_kind, &decoded_payload).unwrap();
        assert_eq!(decoded, cmd);
    }

    #[test]
    fn execute_paste_chord_only_accepts_request_id_and_target_hwnd() {
        let cmd = HostCommand::ExecutePasteChord {
            request_id: 7,
            target_hwnd: 0x0001_0203_0405_0607,
        };
        let (kind, payload) = encode_host_command(&cmd);
        assert_eq!(payload.len(), 12);

        let decoded = decode_host_command(kind, &payload).unwrap();
        assert_eq!(decoded, cmd);

        // Extra trailing bytes (e.g. attempting to smuggle a virtual keycode) must be rejected.
        let mut tampered = payload.clone();
        tampered.push(0x0D);
        assert!(decode_host_command(kind, &tampered).is_err());
    }

    #[test]
    fn transfer_foreground_and_double_click_round_trip() {
        let fg = HostCommand::TransferForeground {
            request_id: 99,
            deskbox_hwnd: 0x123456,
        };
        let (k1, p1) = encode_host_command(&fg);
        assert_eq!(decode_host_command(k1, &p1).unwrap(), fg);

        let dc = HostCommand::SetDesktopDoubleClickEnabled {
            request_id: 100,
            enabled: true,
        };
        let (k2, p2) = encode_host_command(&dc);
        assert_eq!(decode_host_command(k2, &p2).unwrap(), dc);
    }

    #[test]
    fn rejects_invalid_magic_oversized_payload_and_unknown_commands() {
        let mut bad_magic = vec![0u8; HEADER_SIZE];
        bad_magic[0..4].copy_from_slice(&0xDEADBEEFu32.to_le_bytes());
        bad_magic[4] = PROTOCOL_VERSION;
        assert!(read_raw_frame(&mut Cursor::new(bad_magic)).is_err());

        let mut oversized = vec![0u8; HEADER_SIZE];
        oversized[0..4].copy_from_slice(&PROTOCOL_MAGIC.to_le_bytes());
        oversized[4] = PROTOCOL_VERSION;
        oversized[5] = CMD_SHUTDOWN;
        oversized[6..8].copy_from_slice(&(512u16).to_le_bytes());
        assert!(read_raw_frame(&mut Cursor::new(oversized)).is_err());

        assert!(decode_host_command(0xFE, &[1, 2, 3, 4]).is_err());
    }

    #[test]
    fn decodes_64_char_hex_session_token() {
        let hex = "0123456789abcdefABCDEF0123456789abcdefABCDEF0123456789abcdef00ff\r\n";
        let token = decode_hex_token(hex).expect("valid token");
        assert_eq!(token[0], 0x01);
        assert_eq!(token[1], 0x23);
        assert_eq!(token[30], 0x00);
        assert_eq!(token[31], 0xFF);

        assert!(decode_hex_token("short").is_none());
        assert!(decode_hex_token(
            "zzzz456789abcdefABCDEF0123456789abcdefABCDEF0123456789abcdef00ff"
        )
        .is_none());
    }
}
