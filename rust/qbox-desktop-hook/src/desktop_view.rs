use std::collections::{HashMap, HashSet};
use std::ffi::c_void;
use crate::win32::*;

/// 判断坐标是否落在 QBox 屏外隔离区，避免将隔离坐标误记为原生桌面坐标。
#[inline]
pub fn is_quarantine_pos(pt: POINT) -> bool {
    pt.x <= -20000 && pt.y <= -20000
}

pub struct DesktopViewManager {
    pub def_view: HWND,
    pub list_view: HWND,
    pub in_self_op: bool,
    pub all_hidden: bool,
    pub box_handles: Vec<HWND>,
    pub hidden_targets: HashSet<String>,
    pub original_positions: HashMap<String, POINT>,
    pub index_to_target: Vec<String>,
    pub index_is_dir: Vec<bool>,
    pub hidden_indices: Vec<bool>,
    pub saved_auto_arrange: Option<bool>,
}

impl DesktopViewManager {
    pub fn new(def_view: HWND, list_view: HWND) -> Self {
        Self {
            def_view,
            list_view,
            in_self_op: false,
            all_hidden: false,
            box_handles: Vec::new(),
            hidden_targets: HashSet::new(),
            original_positions: HashMap::new(),
            index_to_target: Vec::new(),
            index_is_dir: Vec::new(),
            hidden_indices: Vec::new(),
            saved_auto_arrange: None,
        }
    }

    #[inline]
    pub fn is_index_hidden(&self, index: usize) -> bool {
        index < self.hidden_indices.len() && self.hidden_indices[index]
    }

    /// 确保 SysListView32 启用 WS_CLIPSIBLINGS，防止与 QBox 子窗口重绘互踩闪屏。
    pub unsafe fn ensure_clip_siblings(&self) {
        if IsWindow(self.list_view) == 0 {
            return;
        }
        let style = GetWindowLongPtrW(self.list_view, GWL_STYLE);
        if (style & WS_CLIPSIBLINGS) == 0 {
            SetWindowLongPtrW(self.list_view, GWL_STYLE, style | WS_CLIPSIBLINGS);
            SetWindowPos(
                self.list_view,
                0,
                0,
                0,
                0,
                0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED,
            );
        }
    }

    /// 维持 QBox 盒子/小组件在 SHELLDLL_DefView 内部始终位于 SysListView32 之上（绝不越过外部应用窗口）。
    pub unsafe fn enforce_z_order(&self) {
        if IsWindow(self.def_view) == 0 || IsWindow(self.list_view) == 0 {
            return;
        }
        if self.box_handles.is_empty() {
            return;
        }
        let mut live: Vec<HWND> = Vec::with_capacity(self.box_handles.len());
        for &h in &self.box_handles {
            if h != 0 && IsWindow(h) != 0 && IsWindowVisible(h) != 0 {
                live.push(h);
            }
        }
        if live.is_empty() {
            return;
        }

        // 检查 SysListView32 是否排在了任一活跃 QBox 窗口前面。
        let mut cursor = GetWindow(self.def_view, GW_CHILD);
        let mut seen_listview = false;
        let mut needs_fix = false;
        while cursor != 0 {
            if cursor == self.list_view {
                seen_listview = true;
            } else if seen_listview && live.contains(&cursor) {
                needs_fix = true;
                break;
            }
            cursor = GetWindow(cursor, GW_HWNDNEXT);
        }
        if !needs_fix {
            return;
        }

        // 按顺序把 QBox 窗口放到 SHELLDLL_DefView 内部最顶层（HWND_TOP=0 在子窗口域内仅作用于兄弟间）。
        let mut anchor: HWND = 0;
        for &h in &live {
            SetWindowPos(
                h,
                anchor,
                0,
                0,
                0,
                0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER,
            );
            anchor = h;
        }
    }

    /// 临时关闭桌面「自动排列图标」（保留网格对齐），并记住原状态以便退出时还原。
    unsafe fn suspend_auto_arrange(&mut self, view: *mut c_void) {
        if self.saved_auto_arrange.is_some() {
            return;
        }
        if let Some(view2) = com_query_interface(view, &IID_IFOLDER_VIEW2) {
            let get_flags: unsafe extern "system" fn(*mut c_void, *mut DWORD) -> HRESULT =
                vtable_fn(view2, 25);
            let set_flags: unsafe extern "system" fn(*mut c_void, DWORD, DWORD) -> HRESULT =
                vtable_fn(view2, 24);
            let mut flags: DWORD = 0;
            if get_flags(view2, &mut flags) >= 0 {
                let had = (flags & FWF_AUTOARRANGE) != 0;
                self.saved_auto_arrange = Some(had);
                if had {
                    let _ = set_flags(view2, FWF_AUTOARRANGE, 0);
                }
            }
            com_release(view2);
        }
    }

    /// 退出整理时恢复原「自动排列图标」开关。
    pub unsafe fn restore_auto_arrange(&mut self) {
        if let Some(had) = self.saved_auto_arrange.take() {
            if had {
                if let Some(view) = acquire_desktop_folder_view() {
                    if let Some(view2) = com_query_interface(view, &IID_IFOLDER_VIEW2) {
                        let set_flags: unsafe extern "system" fn(*mut c_void, DWORD, DWORD) -> HRESULT =
                            vtable_fn(view2, 24);
                        let _ = set_flags(view2, FWF_AUTOARRANGE, FWF_AUTOARRANGE);
                        com_release(view2);
                    }
                    com_release(view);
                }
            }
        }
    }

    /// 重建 itemIndex <-> Target 缓存，并同步坐标隔离与显隐。
    pub unsafe fn rebuild_and_apply(&mut self, next_hidden: Option<HashSet<String>>) {
        if let Some(set) = next_hidden {
            self.hidden_targets = set;
        }
        let Some(view) = acquire_desktop_folder_view() else {
            return;
        };

        if !self.hidden_targets.is_empty() {
            self.suspend_auto_arrange(view);
        }

        let item_count_fn: unsafe extern "system" fn(*mut c_void, UINT, *mut i32) -> HRESULT =
            vtable_fn(view, 7);
        let item_fn: unsafe extern "system" fn(*mut c_void, i32, *mut *mut c_void) -> HRESULT =
            vtable_fn(view, 6);
        let get_pos_fn: unsafe extern "system" fn(*mut c_void, *const c_void, *mut POINT) -> HRESULT =
            vtable_fn(view, 11);

        let mut desktop_pidl: *mut c_void = std::ptr::null_mut();
        if SHGetSpecialFolderLocation(0, 0, &mut desktop_pidl) < 0 || desktop_pidl.is_null() {
            com_release(view);
            return;
        }

        let mut count: i32 = 0;
        if item_count_fn(view, SVGIO_ALLVIEW, &mut count) < 0 || count < 0 {
            CoTaskMemFree(desktop_pidl);
            com_release(view);
            return;
        }

        let mut targets = Vec::with_capacity(count as usize);
        let mut is_dirs = Vec::with_capacity(count as usize);
        let mut hidden_flags = Vec::with_capacity(count as usize);
        let mut positions = Vec::with_capacity(count as usize);

        for idx in 0..count {
            let mut child_pidl: *mut c_void = std::ptr::null_mut();
            let mut target_norm = String::new();
            let mut is_dir = false;
            let mut pos = POINT::default();

            if item_fn(view, idx, &mut child_pidl) >= 0 && !child_pidl.is_null() {
                let _ = get_pos_fn(view, child_pidl, &mut pos);
                let full_pidl = ILCombine(desktop_pidl, child_pidl);
                if !full_pidl.is_null() {
                    let mut name_ptr: LPWSTR = std::ptr::null_mut();
                    if SHGetNameFromIDList(full_pidl, SIGDN_FILESYSPATH, &mut name_ptr) >= 0 && !name_ptr.is_null() {
                        let raw = from_wide_ptr(name_ptr);
                        CoTaskMemFree(name_ptr as *mut c_void);
                        is_dir = std::path::Path::new(&raw).is_dir();
                        target_norm = raw.to_lowercase();
                    } else {
                        let mut parse_ptr: LPWSTR = std::ptr::null_mut();
                        if SHGetNameFromIDList(full_pidl, SIGDN_DESKTOPABSOLUTEPARSING, &mut parse_ptr) >= 0 && !parse_ptr.is_null() {
                            target_norm = from_wide_ptr(parse_ptr).to_lowercase();
                            CoTaskMemFree(parse_ptr as *mut c_void);
                        }
                    }
                    CoTaskMemFree(full_pidl);
                }
                CoTaskMemFree(child_pidl);
            }

            let is_hidden = !target_norm.is_empty() && self.hidden_targets.contains(&target_norm);
            targets.push(target_norm);
            is_dirs.push(is_dir);
            hidden_flags.push(is_hidden);
            positions.push(pos);
        }

        CoTaskMemFree(desktop_pidl);

        self.index_to_target = targets;
        self.index_is_dir = is_dirs;
        self.hidden_indices = hidden_flags;

        self.in_self_op = true;
        let mut quarantine_slot: i32 = 0;
        for idx in 0..(count as usize) {
            let target = &self.index_to_target[idx];
            if target.is_empty() {
                continue;
            }
            let pos = positions[idx];
            if self.hidden_indices[idx] {
                if !is_quarantine_pos(pos) {
                    self.original_positions.entry(target.clone()).or_insert(pos);
                }
                let qx = -30000 - (quarantine_slot % 32) * 200;
                let qy = -30000 - (quarantine_slot / 32) * 200;
                quarantine_slot += 1;
                if pos.x != qx || pos.y != qy {
                    set_item_pos32(self.list_view, idx as i32, qx, qy);
                }
                clear_item_selection(self.list_view, idx as i32);
            } else if let Some(orig) = self.original_positions.remove(target) {
                if is_quarantine_pos(pos) {
                    set_item_pos32(self.list_view, idx as i32, orig.x, orig.y);
                }
            }
        }
        self.in_self_op = false;

        com_release(view);
        InvalidateRect(self.list_view, std::ptr::null(), FALSE);
    }

    /// 强制将指定隐藏项压回隔离坐标（防止系统刷新/F5 把隐藏项拉回屏幕）。
    pub unsafe fn enforce_quarantine_for_index(&mut self, index: i32) {
        if index < 0 || (index as usize) >= self.hidden_indices.len() || !self.hidden_indices[index as usize] {
            return;
        }
        let qx = -30000 - (index % 32) * 200;
        let qy = -30000 - (index / 32) * 200;
        self.in_self_op = true;
        set_item_pos32(self.list_view, index, qx, qy);
        self.in_self_op = false;
    }

    /// 从盒子拖回原生桌面空白处时：按鼠标坐标对齐原生网格空位并取消隔离。
    pub unsafe fn restore_at_point(&mut self, targets: &[String], screen_x: i32, screen_y: i32) {
        if targets.is_empty() || IsWindow(self.list_view) == 0 {
            return;
        }
        let mut client_pt = POINT { x: screen_x, y: screen_y };
        ScreenToClient(self.list_view, &mut client_pt);

        let (cell_w, cell_h, origin_x, origin_y, occupied) = self.read_grid_and_occupied();
        let mut used = occupied;

        let base_col = ((client_pt.x - origin_x) as f64 / cell_w as f64).round() as i32;
        let base_row = ((client_pt.y - origin_y) as f64 / cell_h as f64).round() as i32;

        let mut client_rect = RECT::default();
        GetClientRect(self.list_view, &mut client_rect);
        let max_cols = ((client_rect.right - origin_x) / cell_w).max(1);
        let max_rows = ((client_rect.bottom - origin_y) / cell_h).max(1);

        let mut assigned_coords: HashMap<String, POINT> = HashMap::new();
        for (i, raw) in targets.iter().enumerate() {
            let norm = raw.to_lowercase();
            self.hidden_targets.remove(&norm);
            let mut placed: Option<POINT> = None;
            let start_row = base_row + (i as i32);
            // 优先在鼠标所在格向下/向邻近环形搜索空闲网格，确保不与已有原生图标重叠。
            'search: for radius in 0..32i32 {
                for dc in -radius..=radius {
                    for dr in -radius..=radius {
                        if dc.abs().max(dr.abs()) != radius {
                            continue;
                        }
                        let c = (base_col + dc).clamp(0, max_cols - 1);
                        let r = (start_row + dr).clamp(0, max_rows - 1);
                        if !used.contains(&(c, r)) {
                            used.insert((c, r));
                            placed = Some(POINT {
                                x: origin_x + c * cell_w,
                                y: origin_y + r * cell_h,
                            });
                            break 'search;
                        }
                    }
                }
            }
            if let Some(pt) = placed {
                assigned_coords.insert(norm.clone(), pt);
                self.original_positions.insert(norm, pt);
            }
        }

        // 先刷新缓存并落位。
        self.rebuild_and_apply(None);
        // 清理已落位项的原坐标记录，使其归原生桌面自由管理。
        for raw in targets {
            self.original_positions.remove(&raw.to_lowercase());
        }
    }

    unsafe fn read_grid_and_occupied(&self) -> (i32, i32, i32, i32, HashSet<(i32, i32)>) {
        let mut cell_w = 96;
        let mut cell_h = 112;
        if let Some(view) = acquire_desktop_folder_view() {
            let get_spacing: unsafe extern "system" fn(*mut c_void, *mut POINT) -> HRESULT =
                vtable_fn(view, 12);
            let mut sp = POINT::default();
            if get_spacing(view, &mut sp) >= 0 && sp.x > 16 && sp.y > 16 {
                cell_w = sp.x;
                cell_h = sp.y;
            }
            com_release(view);
        }

        let mut origin_x = 0;
        let mut origin_y = 0;
        let mut raw_points: Vec<POINT> = Vec::new();
        for idx in 0..self.index_to_target.len() {
            if self.is_index_hidden(idx) {
                continue;
            }
            let mut pt = POINT::default();
            if SendMessageW(self.list_view, LVM_GETITEMPOSITION, idx, &mut pt as *mut POINT as LPARAM) != 0 {
                if !is_quarantine_pos(pt) {
                    if raw_points.is_empty() {
                        origin_x = pt.x.rem_euclid(cell_w);
                        origin_y = pt.y.rem_euclid(cell_h);
                    }
                    raw_points.push(pt);
                }
            }
        }

        let mut occupied = HashSet::new();
        for pt in raw_points {
            let c = ((pt.x - origin_x) as f64 / cell_w as f64).round() as i32;
            let r = ((pt.y - origin_y) as f64 / cell_h as f64).round() as i32;
            occupied.insert((c, r));
        }
        (cell_w, cell_h, origin_x, origin_y, occupied)
    }

    /// 命中测试某屏幕坐标是否落在原生文件夹图标上（非隐藏）。
    pub unsafe fn hittest_folder_at(&self, screen_x: i32, screen_y: i32) -> Option<String> {
        if IsWindow(self.list_view) == 0 {
            return None;
        }
        let mut pt = POINT { x: screen_x, y: screen_y };
        ScreenToClient(self.list_view, &mut pt);
        let mut info = LVHITTESTINFO {
            pt,
            flags: 0,
            iItem: -1,
            iSubItem: 0,
            iGroup: 0,
        };
        let hit = SendMessageW(self.list_view, LVM_HITTEST, 0, &mut info as *mut LVHITTESTINFO as LPARAM) as i32;
        if hit >= 0 && (hit as usize) < self.index_to_target.len() {
            let idx = hit as usize;
            if !self.is_index_hidden(idx) && self.index_is_dir[idx] {
                return Some(self.index_to_target[idx].clone());
            }
        }
        None
    }

    /// 退出或崩溃时完整还原所有隐藏项到原本的桌面坐标，并恢复原生显示与自动排列开关。
    pub unsafe fn restore_all(&mut self) {
        self.hidden_targets.clear();
        self.rebuild_and_apply(None);
        self.restore_auto_arrange();
        if self.all_hidden && IsWindow(self.list_view) != 0 {
            ShowWindow(self.list_view, SW_SHOW);
            self.all_hidden = false;
        }
    }

    pub unsafe fn set_all_hidden(&mut self, hidden: bool) {
        self.all_hidden = hidden;
        if IsWindow(self.list_view) != 0 {
            ShowWindow(self.list_view, if hidden { SW_HIDE } else { SW_SHOW });
        }
    }
}

unsafe fn set_item_pos32(list_view: HWND, index: i32, x: i32, y: i32) {
    let pt = POINT { x, y };
    SendMessageW(
        list_view,
        LVM_SETITEMPOSITION32,
        index as WPARAM,
        &pt as *const POINT as LPARAM,
    );
}

unsafe fn clear_item_selection(list_view: HWND, index: i32) {
    let mut item: LVITEMW = std::mem::zeroed();
    item.stateMask = LVIS_SELECTED | LVIS_FOCUSED;
    item.state = 0;
    SendMessageW(
        list_view,
        LVM_SETITEMSTATE,
        index as WPARAM,
        &item as *const LVITEMW as LPARAM,
    );
}

unsafe fn acquire_desktop_folder_view() -> Option<*mut c_void> {
    let mut shell_windows: *mut c_void = std::ptr::null_mut();
    if CoCreateInstance(
        &CLSID_SHELL_WINDOWS,
        std::ptr::null_mut(),
        CLSCTX_LOCAL_SERVER | CLSCTX_INPROC_SERVER,
        &IID_ISHELL_WINDOWS,
        &mut shell_windows,
    ) < 0
        || shell_windows.is_null()
    {
        return None;
    }

    // FindWindowSW 位于 IShellWindows vtable 索引 15。
    let find_window_sw: unsafe extern "system" fn(
        *mut c_void,
        *mut VARIANT,
        *mut VARIANT,
        i32,
        *mut i32,
        i32,
        *mut *mut c_void,
    ) -> HRESULT = vtable_fn(shell_windows, 15);

    let mut loc = VARIANT {
        vt: 3, // VT_I4
        val1: 0,
        ..Default::default()
    };
    let mut empty = VARIANT::default();
    let mut hwnd: i32 = 0;
    let mut dispatch: *mut c_void = std::ptr::null_mut();
    let hr = find_window_sw(shell_windows, &mut loc, &mut empty, 8 /* SWC_DESKTOP */, &mut hwnd, 1, &mut dispatch);
    com_release(shell_windows);
    if hr < 0 || dispatch.is_null() {
        return None;
    }

    let service_provider = com_query_interface(dispatch, &IID_ISERVICE_PROVIDER);
    com_release(dispatch);
    let sp = service_provider?;

    let query_service: unsafe extern "system" fn(
        *mut c_void,
        *const GUID,
        *const GUID,
        *mut *mut c_void,
    ) -> HRESULT = vtable_fn(sp, 3);
    let mut browser: *mut c_void = std::ptr::null_mut();
    let hr = query_service(sp, &SID_STOP_LEVEL_BROWSER, &IID_ISHELL_BROWSER, &mut browser);
    com_release(sp);
    if hr < 0 || browser.is_null() {
        return None;
    }

    // QueryActiveShellView 位于 IShellBrowser vtable 索引 15。
    let query_active_view: unsafe extern "system" fn(*mut c_void, *mut *mut c_void) -> HRESULT =
        vtable_fn(browser, 15);
    let mut shell_view: *mut c_void = std::ptr::null_mut();
    let hr = query_active_view(browser, &mut shell_view);
    com_release(browser);
    if hr < 0 || shell_view.is_null() {
        return None;
    }

    let folder_view = com_query_interface(shell_view, &IID_IFOLDER_VIEW);
    com_release(shell_view);
    folder_view
}
