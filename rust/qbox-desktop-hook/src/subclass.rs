use std::cell::RefCell;
use std::collections::HashSet;
use std::sync::atomic::{AtomicBool, Ordering};
use crate::desktop_view::DesktopViewManager;
use crate::ipc::{self, HookCommand};
use crate::win32::*;

const SUBCLASS_ID: UINT_PTR = 0x5142_4F58; // "QBOX"

thread_local! {
    static VIEW_STATE: RefCell<Option<DesktopViewManager>> = const { RefCell::new(None) };
}

static NEEDS_REBUILD: AtomicBool = AtomicBool::new(false);
static DETACHED: AtomicBool = AtomicBool::new(false);

pub unsafe fn install_subclasses(def_view: HWND, list_view: HWND) -> bool {
    DETACHED.store(false, Ordering::SeqCst);
    let mut mgr = DesktopViewManager::new(def_view, list_view);
    mgr.ensure_clip_siblings();
    mgr.rebuild_and_apply(None);

    VIEW_STATE.with(|cell| {
        *cell.borrow_mut() = Some(mgr);
    });

    let ok_lv = SetWindowSubclass(list_view, list_view_proc, SUBCLASS_ID, 0) != 0;
    let ok_dv = SetWindowSubclass(def_view, def_view_proc, SUBCLASS_ID, 0) != 0;
    if !ok_lv || !ok_dv {
        cleanup_subclasses();
        return false;
    }
    true
}

unsafe fn cleanup_subclasses() {
    if DETACHED.swap(true, Ordering::SeqCst) {
        return;
    }
    let taken = VIEW_STATE.with(|cell| cell.borrow_mut().take());
    if let Some(mut mgr) = taken {
        mgr.restore_all();
        if IsWindow(mgr.list_view) != 0 {
            RemoveWindowSubclass(mgr.list_view, list_view_proc, SUBCLASS_ID);
        }
        if IsWindow(mgr.def_view) != 0 {
            RemoveWindowSubclass(mgr.def_view, def_view_proc, SUBCLASS_ID);
        }
    }
    ipc::signal_stop();
    ipc::signal_detach_done();
}

unsafe extern "system" fn def_view_proc(
    hwnd: HWND,
    msg: UINT,
    wp: WPARAM,
    lp: LPARAM,
    _id: UINT_PTR,
    _ref_data: DWORD_PTR,
) -> LRESULT {
    let res = std::panic::catch_unwind(|| {
        match msg {
            WM_QBOX_CMD => {
                process_pending_commands(hwnd);
                return 0;
            }
            WM_QBOX_DETACH | WM_DESTROY => {
                cleanup_subclasses();
                if msg == WM_QBOX_DETACH {
                    return 0;
                }
            }
            WM_NOTIFY if lp != 0 => {
                let hdr = &*(lp as *const NMHDR);
                let handled = VIEW_STATE.with(|cell| {
                    let borrow = cell.borrow();
                    let Some(mgr) = borrow.as_ref() else {
                        return None;
                    };
                    if hdr.hwndFrom == mgr.list_view && hdr.code == NM_CUSTOMDRAW {
                        let cd = &*(lp as *const NMCUSTOMDRAW);
                        if cd.dwDrawStage == CDDS_PREPAINT {
                            return Some(CDRF_NOTIFYITEMDRAW);
                        }
                        if cd.dwDrawStage == CDDS_ITEMPREPAINT && mgr.is_index_hidden(cd.dwItemSpec) {
                            return Some(CDRF_SKIPDEFAULT);
                        }
                    } else if hdr.hwndFrom == mgr.list_view && hdr.code == NM_SETFOCUS {
                        mgr.enforce_z_order();
                    }
                    None
                });
                if let Some(code) = handled {
                    return code;
                }
            }
            WM_PARENTNOTIFY => {
                let r = DefSubclassProc(hwnd, msg, wp, lp);
                VIEW_STATE.with(|cell| {
                    if let Some(mgr) = cell.borrow().as_ref() {
                        mgr.enforce_z_order();
                    }
                });
                return r;
            }
            _ => {}
        }
        DefSubclassProc(hwnd, msg, wp, lp)
    });

    res.unwrap_or_else(|_| DefSubclassProc(hwnd, msg, wp, lp))
}

unsafe extern "system" fn list_view_proc(
    hwnd: HWND,
    msg: UINT,
    wp: WPARAM,
    lp: LPARAM,
    _id: UINT_PTR,
    _ref_data: DWORD_PTR,
) -> LRESULT {
    let res = std::panic::catch_unwind(|| {
        match msg {
            WM_DESTROY => {
                cleanup_subclasses();
            }
            LVM_SETITEMSTATE if lp != 0 => {
                let lvi = &*(lp as *const LVITEMW);
                let action = VIEW_STATE.with(|cell| {
                    let mut borrow = cell.borrow_mut();
                    let Some(mgr) = borrow.as_mut() else {
                        return 0; // pass through
                    };
                    if mgr.in_self_op || (lvi.stateMask & (LVIS_SELECTED | LVIS_FOCUSED)) == 0 {
                        return 0;
                    }
                    if wp == (-1isize) as usize && (lvi.state & LVIS_SELECTED) != 0 {
                        // Ctrl+A 全选：拆分为只选中非隐藏项，绝不选中入盒文件。
                        mgr.in_self_op = true;
                        let mut item: LVITEMW = std::ptr::read(lvi);
                        for idx in 0..mgr.hidden_indices.len() {
                            if !mgr.hidden_indices[idx] {
                                SendMessageW(hwnd, LVM_SETITEMSTATE, idx, &mut item as *mut LVITEMW as LPARAM);
                            }
                        }
                        mgr.in_self_op = false;
                        return 1; // handled
                    }
                    if wp != (-1isize) as usize && mgr.is_index_hidden(wp) && (lvi.state & (LVIS_SELECTED | LVIS_FOCUSED)) != 0 {
                        return 1; // block selecting hidden item
                    }
                    0
                });
                if action == 1 {
                    return TRUE as LRESULT;
                }
            }
            LVM_SETITEMPOSITION | LVM_SETITEMPOSITION32 => {
                let block = VIEW_STATE.with(|cell| {
                    let borrow = cell.borrow();
                    borrow.as_ref().is_some_and(|mgr| !mgr.in_self_op && mgr.is_index_hidden(wp))
                });
                if block {
                    VIEW_STATE.with(|cell| {
                        if let Some(mgr) = cell.borrow_mut().as_mut() {
                            mgr.enforce_quarantine_for_index(wp as i32);
                        }
                    });
                    return TRUE as LRESULT;
                }
            }
            LVM_HITTEST | LVM_SUBITEMHITTEST if lp != 0 => {
                let hit = DefSubclassProc(hwnd, msg, wp, lp);
                if hit >= 0 {
                    let is_hidden = VIEW_STATE.with(|cell| {
                        cell.borrow().as_ref().is_some_and(|mgr| mgr.is_index_hidden(hit as usize))
                    });
                    if is_hidden {
                        let info = &mut *(lp as *mut LVHITTESTINFO);
                        info.iItem = -1;
                        return -1;
                    }
                }
                return hit;
            }
            WM_LBUTTONDBLCLK => {
                let x = (lp & 0xFFFF) as i16 as i32;
                let y = ((lp >> 16) & 0xFFFF) as i16 as i32;
                let mut info = LVHITTESTINFO {
                    pt: POINT { x, y },
                    flags: 0,
                    iItem: -1,
                    iSubItem: 0,
                    iGroup: 0,
                };
                let hit = DefSubclassProc(hwnd, LVM_HITTEST, 0, &mut info as *mut LVHITTESTINFO as LPARAM);
                if hit < 0 {
                    ipc::send_line("BLANK_DBLCLK");
                }
            }
            WM_LBUTTONDOWN | WM_SETFOCUS => {
                let r = DefSubclassProc(hwnd, msg, wp, lp);
                VIEW_STATE.with(|cell| {
                    if let Some(mgr) = cell.borrow().as_ref() {
                        mgr.enforce_z_order();
                    }
                });
                return r;
            }
            LVM_INSERTITEMA | LVM_INSERTITEMW | LVM_DELETEITEM | LVM_DELETEALLITEMS => {
                let r = DefSubclassProc(hwnd, msg, wp, lp);
                if !NEEDS_REBUILD.swap(true, Ordering::SeqCst) {
                    VIEW_STATE.with(|cell| {
                        if let Some(mgr) = cell.borrow().as_ref() {
                            PostMessageW(mgr.def_view, WM_QBOX_CMD, 0, 0);
                        }
                    });
                }
                return r;
            }
            _ => {}
        }
        DefSubclassProc(hwnd, msg, wp, lp)
    });

    res.unwrap_or_else(|_| DefSubclassProc(hwnd, msg, wp, lp))
}

unsafe fn process_pending_commands(def_view: HWND) {
    let rebuild_only = NEEDS_REBUILD.swap(false, Ordering::SeqCst);
    let cmds = ipc::pop_all_commands();

    let mut should_detach = false;
    VIEW_STATE.with(|cell| {
        let mut borrow = cell.borrow_mut();
        let Some(mgr) = borrow.as_mut() else {
            return;
        };
        if rebuild_only && cmds.is_empty() {
            mgr.rebuild_and_apply(None);
            return;
        }
        for cmd in cmds {
            match cmd {
                HookCommand::SyncHidden(items) => {
                    let set: HashSet<String> = items.into_iter().map(|s| s.to_lowercase()).collect();
                    mgr.rebuild_and_apply(Some(set));
                }
                HookCommand::RestoreAt { targets, screen_x, screen_y } => {
                    mgr.restore_at_point(&targets, screen_x, screen_y);
                }
                HookCommand::SetBoxHandles(handles) => {
                    mgr.box_handles = handles;
                    mgr.enforce_z_order();
                }
                HookCommand::SetAllHidden(hidden) => {
                    mgr.set_all_hidden(hidden);
                }
                HookCommand::HitTest { req_id, screen_x, screen_y } => {
                    let folder = mgr.hittest_folder_at(screen_x, screen_y);
                    let on_desktop = IsWindow(def_view) != 0;
                    let line = match folder {
                        Some(path) => format!("HITTEST_RES\t{}\t{}\t{}", req_id, if on_desktop { 1 } else { 0 }, ipc::escape(&path)),
                        None => format!("HITTEST_RES\t{}\t{}\t", req_id, if on_desktop { 1 } else { 0 }),
                    };
                    ipc::send_line(&line);
                }
                HookCommand::Detach => {
                    should_detach = true;
                }
            }
        }
    });

    if should_detach {
        cleanup_subclasses();
    }
}
