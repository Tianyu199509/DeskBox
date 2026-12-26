// SPDX-License-Identifier: GPL-3.0-only
//! Only standard allow/deny ACL entries. No policy changes, ACL edits or elevation.
use windows_sys::Win32::Storage::FileSystem::{FILE_GENERIC_EXECUTE, FILE_GENERIC_READ};

use std::{fs::File, os::windows::io::AsRawHandle, ptr};
use windows_sys::Win32::{
    Foundation::{CloseHandle, ERROR_SUCCESS, GENERIC_EXECUTE, GENERIC_READ, LocalFree},
    Security::{
        ACCESS_ALLOWED_ACE, ACE_HEADER, ACL,
        Authorization::{GetSecurityInfo, SE_FILE_OBJECT},
        DACL_SECURITY_INFORMATION, EqualSid, GetAce, GetLengthSid, GetTokenInformation,
        INHERIT_ONLY_ACE, IsValidAcl, IsValidSid, IsWellKnownSid, OWNER_SECURITY_INFORMATION, PSID,
        TOKEN_ELEVATION, TOKEN_QUERY, TOKEN_USER, TokenElevation, TokenUser,
        WinBuiltinAdministratorsSid, WinLocalSystemSid,
    },
    System::Threading::{GetCurrentProcess, OpenProcessToken},
};

fn safe_entry(kind: u8, flags: u8, mask: u32, trusted: bool) -> bool {
    const READ_ONLY: u32 =
        FILE_GENERIC_READ | FILE_GENERIC_EXECUTE | GENERIC_READ | GENERIC_EXECUTE;
    match kind {
        0 => u32::from(flags) & INHERIT_ONLY_ACE != 0 || trusted || mask & !READ_ONLY == 0,
        1 => true, // A denial cannot add permissions.
        _ => false,
    }
}

// SAFETY: user and owner come from the token and the same live security
// descriptor as acl. Neither the descriptor nor the ACL is written to.
unsafe fn restricted(acl: *mut ACL, owner: PSID, user: PSID) -> bool {
    unsafe {
        if acl.is_null()
            || owner.is_null()
            || user.is_null()
            || IsValidAcl(acl) == 0
            || IsValidSid(owner) == 0
            || IsValidSid(user) == 0
            || EqualSid(user, owner) == 0
            || (*acl).AceCount == 0
        {
            return false;
        }
        for index in 0..u32::from((*acl).AceCount) {
            let mut raw = ptr::null_mut();
            if GetAce(acl, index, &mut raw) == 0 || raw.is_null() {
                return false;
            }
            let header = ptr::read_unaligned(raw.cast::<ACE_HEADER>());
            // Allow and deny ACEs share the same two-DWORD prefix and SID.
            let prefix = std::mem::offset_of!(ACCESS_ALLOWED_ACE, SidStart);
            let len = usize::from(header.AceSize);
            if header.AceType > 1 || len < prefix + 8 {
                return false;
            }
            let sid = raw.cast::<u8>().add(prefix);
            let sid_len = 8 + usize::from(*sid.add(1)) * 4;
            if sid_len != len - prefix
                || IsValidSid(sid.cast()) == 0
                || GetLengthSid(sid.cast()) as usize != sid_len
            {
                return false;
            }
            let trusted = EqualSid(user, sid.cast()) != 0
                || IsWellKnownSid(sid.cast(), WinLocalSystemSid) != 0
                || IsWellKnownSid(sid.cast(), WinBuiltinAdministratorsSid) != 0;
            let ace = ptr::read_unaligned(raw.cast::<ACCESS_ALLOWED_ACE>());
            if !safe_entry(header.AceType, header.AceFlags, ace.Mask, trusted) {
                return false;
            }
        }
        true
    }
}

// Re-read from the held object, not its name. Unexpected ownership or a
// writable shared folder leaves only the explicit Explorer handoff.
pub(super) fn private(file: &File) -> bool {
    if cfg!(test) || crate::testing() {
        return false;
    }
    let mut token = ptr::null_mut();
    let mut info = [0usize; 128];
    let mut elevation = TOKEN_ELEVATION::default();
    let mut size = 0;
    let (mut owner, mut acl, mut desc) = (ptr::null_mut(), ptr::null_mut(), ptr::null_mut());
    // SAFETY: both token buffers are aligned, backed for the whole call and
    // consumed before dropping the security descriptor that owns owner/acl.
    unsafe {
        if OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token) == 0 {
            return false;
        }
        let ok = GetTokenInformation(
            token,
            TokenElevation,
            (&mut elevation as *mut TOKEN_ELEVATION).cast(),
            size_of_val(&elevation) as u32,
            &mut size,
        ) != 0
            && elevation.TokenIsElevated == 0
            && GetTokenInformation(
                token,
                TokenUser,
                info.as_mut_ptr().cast(),
                size_of_val(&info) as u32,
                &mut size,
            ) != 0;
        CloseHandle(token);
        if !ok {
            return false;
        }
        let user = (*info.as_ptr().cast::<TOKEN_USER>()).User.Sid;
        let status = GetSecurityInfo(
            file.as_raw_handle(),
            SE_FILE_OBJECT,
            OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION,
            &mut owner,
            ptr::null_mut(),
            &mut acl,
            ptr::null_mut(),
            &mut desc,
        );
        if status != ERROR_SUCCESS || desc.is_null() {
            return false;
        }
        let result = restricted(acl, owner, user);
        LocalFree(desc);
        result
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use windows_sys::Win32::Storage::FileSystem::{
        DELETE, FILE_DELETE_CHILD, FILE_WRITE_DATA, WRITE_DAC, WRITE_OWNER,
    };
    #[test]
    fn only_the_owner_system_and_administrators_may_have_write_access() {
        assert!(safe_entry(
            0,
            0,
            FILE_GENERIC_READ | FILE_GENERIC_EXECUTE,
            false
        ));
        for mask in [
            FILE_WRITE_DATA,
            DELETE,
            FILE_DELETE_CHILD,
            WRITE_DAC,
            WRITE_OWNER,
            0x10000000,
            0x40000000,
        ] {
            assert!(safe_entry(0, 0, mask, true));
            assert!(!safe_entry(0, 0, mask, false));
            assert!(!safe_entry(0, 0x10, mask, false));
            assert!(safe_entry(1, 0, mask, false));
            assert!(safe_entry(0, 8, mask, false));
        }
    }
    #[test]
    fn unsupported_or_conditional_access_rules_refuse_automatic_transfer() {
        for kind in [2, 5, 9, 10, 255] {
            assert!(!safe_entry(kind, 0, FILE_GENERIC_READ, true));
        }
        assert!(!safe_entry(0, 0, 0x01000000, false));
    }
}
