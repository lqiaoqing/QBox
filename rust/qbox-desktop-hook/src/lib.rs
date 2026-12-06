mod desktop_view;
mod ipc;
mod subclass;
mod win32;

use std::sync::atomic::{AtomicBool, Ordering};
use win32::*;

static ATTACHED: AtomicBool = AtomicBool::new(false);

/// WH_CALLWNDPROC 一次性引导入口：仅在收到 QBox 发起的 WM_QBOX_ATTACH 时初始化进程内子类化与 IPC。
#[no_mangle]
pub unsafe extern "system" fn QBoxHookBootstrapProc(
    code: i32,
    w_param: WPARAM,
    l_param: LPARAM,
) -> LRESULT {
    let _ = std::panic::catch_unwind(|| {
        if code >= 0 && l_param != 0 {
            let msg = &*(l_param as *const CWPSTRUCT);
            if msg.message == WM_QBOX_ATTACH && !ATTACHED.swap(true, Ordering::SeqCst) {
                let def_view = msg.hwnd;
                let lv_class = to_wide_null("SysListView32");
                let list_view = FindWindowExW(def_view, 0, lv_class.as_ptr(), std::ptr::null());
                if list_view != 0 {
                    let mut h_self: HMODULE = 0;
                    // 自增模块引用计数，确保 QBox 摘除临时 WH_CALLWNDPROC 钩子后 DLL 继续留在 explorer.exe。
                    if GetModuleHandleExW(
                        GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
                        QBoxHookBootstrapProc as *const std::ffi::c_void,
                        &mut h_self,
                    ) != 0
                        && h_self != 0
                    {
                        let qbox_pid = msg.wParam as DWORD;
                        let token = msg.lParam as u32;
                        if subclass::install_subclasses(def_view, list_view)
                            && ipc::start_ipc_and_watchdog(h_self, def_view, qbox_pid, token)
                        {
                            return;
                        }
                    }
                }
                ATTACHED.store(false, Ordering::SeqCst);
            }
        }
    });

    CallNextHookEx(0, code, w_param, l_param)
}
