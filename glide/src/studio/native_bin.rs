// SPDX-License-Identifier: GPL-3.0-only
//! Glide Rust. Adapted from DeskBox 1.6.5 © 2026 Tianyu Zhu.
//! Count only. The host owns consent, the worker and the polling schedule.

use super::recycle::{Adapter, Failure};
use std::convert::Infallible;
use windows_sys::Win32::{Foundation::S_OK, UI::Shell::SHQUERYRBINFO};

#[cfg(test)]
mod tests;

#[derive(Default)]
pub(super) struct WindowsBin {
    // A test build never calls the Shell, even on an explicit subscription.
    #[cfg(test)]
    query: Option<fn(&mut SHQUERYRBINFO) -> i32>,
}

impl Adapter for WindowsBin {
    type Watch = ();
    // No valid source or receipt can be manufactured by the host.
    type Identity = Infallible;
    type Receipt = Infallible;

    fn watch(&mut self) -> Option<()> {
        Some(())
    }

    fn count(&mut self) -> Option<i64> {
        const SIZE: u32 = size_of::<SHQUERYRBINFO>() as u32;
        let mut info = SHQUERYRBINFO {
            cbSize: SIZE,
            i64Size: 0,
            // An unwritten result is unavailable. Only an explicit zero means empty.
            i64NumItems: -1,
        };
        #[cfg(test)]
        let status = self.query?(&mut info);
        #[cfg(not(test))]
        let status = {
            use windows_sys::Win32::UI::Shell::SHQueryRecycleBinW;
            if crate::testing() {
                return None;
            }
            // SAFETY: null requests the aggregate count. The initialized native
            // buffer has the specified size and is exclusive for this synchronous call.
            unsafe { SHQueryRecycleBinW(std::ptr::null(), &mut info) }
        };
        (status == S_OK && info.cbSize == SIZE && info.i64NumItems >= 0).then_some(info.i64NumItems)
    }

    fn inspect(&mut self, _path: &str) -> Result<Self::Identity, Failure> {
        // IFileOperationProgressSink::PreDeleteItem cannot atomically bind a file identity
        // to an undo receipt. PostDeleteItem can arrive without a recycled item,
        // or never arrive after a crash. Reject before opening even a shortcut.
        Err(Failure::Blocked)
    }

    fn move_to_bin(
        &mut self,
        _path: &str,
        _expected: &Self::Identity,
    ) -> Result<Self::Receipt, Failure> {
        Err(Failure::Blocked)
    }

    fn restore(&mut self, _path: &str, _receipt: &Self::Receipt) -> Result<(), Failure> {
        Err(Failure::Blocked)
    }
}
