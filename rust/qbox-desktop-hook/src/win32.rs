#![allow(non_snake_case, non_camel_case_types, dead_code)]

use std::ffi::c_void;

pub type HWND = isize;
pub type HINSTANCE = isize;
pub type HMODULE = isize;
pub type HHOOK = isize;
pub type HANDLE = isize;
pub type WPARAM = usize;
pub type LPARAM = isize;
pub type LRESULT = isize;
pub type HRESULT = i32;
pub type BOOL = i32;
pub type DWORD = u32;
pub type UINT = u32;
pub type UINT_PTR = usize;
pub type DWORD_PTR = usize;
pub type LPWSTR = *mut u16;
pub type LPCWSTR = *const u16;

pub const TRUE: BOOL = 1;
pub const FALSE: BOOL = 0;

pub const WH_CALLWNDPROC: i32 = 4;

pub const WM_DESTROY: UINT = 0x0002;
pub const WM_NOTIFY: UINT = 0x004E;
pub const WM_PARENTNOTIFY: UINT = 0x0210;
pub const WM_WINDOWPOSCHANGING: UINT = 0x0046;
pub const WM_SETFOCUS: UINT = 0x0007;
pub const WM_LBUTTONDOWN: UINT = 0x0201;
pub const WM_LBUTTONDBLCLK: UINT = 0x0203;
pub const WM_APP: UINT = 0x8000;

pub const WM_QBOX_ATTACH: UINT = WM_APP + 0x410;
pub const WM_QBOX_CMD: UINT = WM_APP + 0x411;
pub const WM_QBOX_DETACH: UINT = WM_APP + 0x412;

pub const NM_FIRST: usize = 0;
pub const NM_CUSTOMDRAW: usize = NM_FIRST.wrapping_sub(12);
pub const NM_SETFOCUS: usize = NM_FIRST.wrapping_sub(7);

pub const CDDS_PREPAINT: DWORD = 0x00000001;
pub const CDDS_ITEM: DWORD = 0x00010000;
pub const CDDS_ITEMPREPAINT: DWORD = CDDS_ITEM | CDDS_PREPAINT;

pub const CDRF_DODEFAULT: LRESULT = 0x00000000;
pub const CDRF_SKIPDEFAULT: LRESULT = 0x00000004;
pub const CDRF_NOTIFYITEMDRAW: LRESULT = 0x00000020;

pub const LVM_FIRST: UINT = 0x1000;
pub const LVM_GETITEMCOUNT: UINT = LVM_FIRST + 4;
pub const LVM_GETITEMPOSITION: UINT = LVM_FIRST + 16;
pub const LVM_HITTEST: UINT = LVM_FIRST + 18;
pub const LVM_SETITEMSTATE: UINT = LVM_FIRST + 43;
pub const LVM_SETITEMPOSITION32: UINT = LVM_FIRST + 49;
pub const LVM_SETITEMPOSITION: UINT = LVM_FIRST + 15;
pub const LVM_SUBITEMHITTEST: UINT = LVM_FIRST + 57;
pub const LVM_INSERTITEMA: UINT = LVM_FIRST + 7;
pub const LVM_INSERTITEMW: UINT = LVM_FIRST + 77;
pub const LVM_DELETEITEM: UINT = LVM_FIRST + 8;
pub const LVM_DELETEALLITEMS: UINT = LVM_FIRST + 9;

pub const LVIS_FOCUSED: UINT = 0x0001;
pub const LVIS_SELECTED: UINT = 0x0002;

pub const GWL_STYLE: i32 = -16;
pub const WS_CLIPSIBLINGS: isize = 0x04000000;

pub const SW_HIDE: i32 = 0;
pub const SW_SHOW: i32 = 5;

pub const SWP_NOSIZE: UINT = 0x0001;
pub const SWP_NOMOVE: UINT = 0x0002;
pub const SWP_NOZORDER: UINT = 0x0004;
pub const SWP_NOACTIVATE: UINT = 0x0010;
pub const SWP_FRAMECHANGED: UINT = 0x0020;
pub const SWP_NOOWNERZORDER: UINT = 0x0200;

pub const GW_CHILD: UINT = 5;
pub const GW_HWNDNEXT: UINT = 2;

pub const FWF_AUTOARRANGE: DWORD = 0x00000001;
pub const SVGIO_ALLVIEW: UINT = 2;
pub const SIGDN_NORMALDISPLAY: u32 = 0x00000000;
pub const SIGDN_DESKTOPABSOLUTEPARSING: u32 = 0x80028000;
pub const SIGDN_FILESYSPATH: u32 = 0x80058000;

pub const GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS: DWORD = 0x00000004;
pub const PROCESS_SYNCHRONIZE: DWORD = 0x00100000;
pub const INFINITE: DWORD = 0xFFFFFFFF;
pub const WAIT_OBJECT_0: DWORD = 0;

pub const GENERIC_READ: DWORD = 0x80000000;
pub const GENERIC_WRITE: DWORD = 0x40000000;
pub const OPEN_EXISTING: DWORD = 3;
pub const INVALID_HANDLE_VALUE: HANDLE = -1;

pub const COINIT_APARTMENTTHREADED: DWORD = 0x2;
pub const CLSCTX_LOCAL_SERVER: DWORD = 0x4;
pub const CLSCTX_INPROC_SERVER: DWORD = 0x1;

#[repr(C)]
#[derive(Copy, Clone, Default)]
pub struct POINT {
    pub x: i32,
    pub y: i32,
}

#[repr(C)]
#[derive(Copy, Clone, Default)]
pub struct RECT {
    pub left: i32,
    pub top: i32,
    pub right: i32,
    pub bottom: i32,
}

#[repr(C)]
pub struct CWPSTRUCT {
    pub lParam: LPARAM,
    pub wParam: WPARAM,
    pub message: UINT,
    pub hwnd: HWND,
}

#[repr(C)]
pub struct NMHDR {
    pub hwndFrom: HWND,
    pub idFrom: usize,
    pub code: usize,
}

#[repr(C)]
pub struct NMCUSTOMDRAW {
    pub hdr: NMHDR,
    pub dwDrawStage: DWORD,
    pub hdc: isize,
    pub rc: RECT,
    pub dwItemSpec: usize,
    pub uItemState: UINT,
    pub lItemlParam: LPARAM,
}

#[repr(C)]
pub struct LVITEMW {
    pub mask: UINT,
    pub iItem: i32,
    pub iSubItem: i32,
    pub state: UINT,
    pub stateMask: UINT,
    pub pszText: LPWSTR,
    pub cchTextMax: i32,
    pub iImage: i32,
    pub lParam: LPARAM,
    pub iIndent: i32,
    pub iGroupId: i32,
    pub cColumns: UINT,
    pub puColumns: *mut UINT,
    pub piColFmt: *mut i32,
    pub iGroup: i32,
}

#[repr(C)]
pub struct LVHITTESTINFO {
    pub pt: POINT,
    pub flags: UINT,
    pub iItem: i32,
    pub iSubItem: i32,
    pub iGroup: i32,
}

#[repr(C)]
pub struct GUID {
    pub data1: u32,
    pub data2: u16,
    pub data3: u16,
    pub data4: [u8; 8],
}

#[repr(C)]
#[derive(Copy, Clone)]
pub struct VARIANT {
    pub vt: u16,
    pub wReserved1: u16,
    pub wReserved2: u16,
    pub wReserved3: u16,
    pub val1: usize,
    pub val2: usize,
}

impl Default for VARIANT {
    fn default() -> Self {
        Self {
            vt: 0,
            wReserved1: 0,
            wReserved2: 0,
            wReserved3: 0,
            val1: 0,
            val2: 0,
        }
    }
}

pub const CLSID_SHELL_WINDOWS: GUID = GUID {
    data1: 0x9BA05972,
    data2: 0xF6A8,
    data3: 0x11CF,
    data4: [0xA4, 0x42, 0x00, 0xA0, 0xC9, 0x0A, 0x8F, 0x39],
};

pub const IID_ISHELL_WINDOWS: GUID = GUID {
    data1: 0x85CB6900,
    data2: 0x4D95,
    data3: 0x11CF,
    data4: [0x96, 0x0C, 0x00, 0x80, 0xC7, 0xF4, 0xEE, 0x85],
};

pub const SID_STOP_LEVEL_BROWSER: GUID = GUID {
    data1: 0x4C96BE40,
    data2: 0x915C,
    data3: 0x11CF,
    data4: [0x99, 0xD3, 0x00, 0xAA, 0x00, 0x4A, 0xE8, 0x37],
};

pub const IID_ISERVICE_PROVIDER: GUID = GUID {
    data1: 0x6D5140C1,
    data2: 0x7436,
    data3: 0x11CE,
    data4: [0x80, 0x34, 0x00, 0xAA, 0x00, 0x60, 0x09, 0xFA],
};

pub const IID_ISHELL_BROWSER: GUID = GUID {
    data1: 0x000214E2,
    data2: 0x0000,
    data3: 0x0000,
    data4: [0xC0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46],
};

pub const IID_IFOLDER_VIEW: GUID = GUID {
    data1: 0xCDE725B0,
    data2: 0xCCC9,
    data3: 0x4519,
    data4: [0x91, 0x7E, 0x32, 0x5D, 0x72, 0xFA, 0xB4, 0xCE],
};

pub const IID_IFOLDER_VIEW2: GUID = GUID {
    data1: 0x1AF3A467,
    data2: 0x214F,
    data3: 0x4298,
    data4: [0x90, 0x8E, 0x06, 0xB0, 0x3E, 0x0B, 0x39, 0xF9],
};

pub type SUBCLASSPROC = unsafe extern "system" fn(
    hWnd: HWND,
    uMsg: UINT,
    wParam: WPARAM,
    lParam: LPARAM,
    uIdSubclass: UINT_PTR,
    dwRefData: DWORD_PTR,
) -> LRESULT;

#[link(name = "user32")]
extern "system" {
    pub fn CallNextHookEx(hhk: HHOOK, nCode: i32, wParam: WPARAM, lParam: LPARAM) -> LRESULT;
    pub fn FindWindowExW(
        hwndParent: HWND,
        hwndChildAfter: HWND,
        lpszClass: LPCWSTR,
        lpszWindow: LPCWSTR,
    ) -> HWND;
    pub fn GetClassNameW(hWnd: HWND, lpClassName: LPWSTR, nMaxCount: i32) -> i32;
    pub fn GetWindowThreadProcessId(hWnd: HWND, lpdwProcessId: *mut DWORD) -> DWORD;
    pub fn GetWindowLongPtrW(hWnd: HWND, nIndex: i32) -> isize;
    pub fn SetWindowLongPtrW(hWnd: HWND, nIndex: i32, dwNewLong: isize) -> isize;
    pub fn SetWindowPos(
        hWnd: HWND,
        hWndInsertAfter: HWND,
        X: i32,
        Y: i32,
        cx: i32,
        cy: i32,
        uFlags: UINT,
    ) -> BOOL;
    pub fn GetWindow(hWnd: HWND, uCmd: UINT) -> HWND;
    pub fn IsWindow(hWnd: HWND) -> BOOL;
    pub fn IsWindowVisible(hWnd: HWND) -> BOOL;
    pub fn ShowWindow(hWnd: HWND, nCmdShow: i32) -> BOOL;
    pub fn InvalidateRect(hWnd: HWND, lpRect: *const RECT, bErase: BOOL) -> BOOL;
    pub fn SendMessageW(hWnd: HWND, Msg: UINT, wParam: WPARAM, lParam: LPARAM) -> LRESULT;
    pub fn PostMessageW(hWnd: HWND, Msg: UINT, wParam: WPARAM, lParam: LPARAM) -> BOOL;
    pub fn ScreenToClient(hWnd: HWND, lpPoint: *mut POINT) -> BOOL;
    pub fn GetCursorPos(lpPoint: *mut POINT) -> BOOL;
    pub fn GetClientRect(hWnd: HWND, lpRect: *mut RECT) -> BOOL;
}

#[link(name = "comctl32")]
extern "system" {
    pub fn SetWindowSubclass(
        hWnd: HWND,
        pfnSubclass: SUBCLASSPROC,
        uIdSubclass: UINT_PTR,
        dwRefData: DWORD_PTR,
    ) -> BOOL;
    pub fn RemoveWindowSubclass(
        hWnd: HWND,
        pfnSubclass: SUBCLASSPROC,
        uIdSubclass: UINT_PTR,
    ) -> BOOL;
    pub fn DefSubclassProc(hWnd: HWND, uMsg: UINT, wParam: WPARAM, lParam: LPARAM) -> LRESULT;
}

#[link(name = "kernel32")]
extern "system" {
    pub fn GetCurrentProcessId() -> DWORD;
    pub fn GetModuleHandleExW(
        dwFlags: DWORD,
        lpModuleName: *const c_void,
        phModule: *mut HMODULE,
    ) -> BOOL;
    pub fn OpenProcess(dwDesiredAccess: DWORD, bInheritHandle: BOOL, dwProcessId: DWORD) -> HANDLE;
    pub fn WaitForSingleObject(hHandle: HANDLE, dwMilliseconds: DWORD) -> DWORD;
    pub fn CloseHandle(hObject: HANDLE) -> BOOL;
    pub fn FreeLibraryAndExitThread(hLibModule: HMODULE, dwExitCode: DWORD) -> !;
    pub fn CreateFileW(
        lpFileName: LPCWSTR,
        dwDesiredAccess: DWORD,
        dwShareMode: DWORD,
        lpSecurityAttributes: *const c_void,
        dwCreationDisposition: DWORD,
        dwFlagsAndAttributes: DWORD,
        hTemplateFile: HANDLE,
    ) -> HANDLE;
    pub fn ReadFile(
        hFile: HANDLE,
        lpBuffer: *mut c_void,
        nNumberOfBytesToRead: DWORD,
        lpNumberOfBytesRead: *mut DWORD,
        lpOverlapped: *mut c_void,
    ) -> BOOL;
    pub fn WriteFile(
        hFile: HANDLE,
        lpBuffer: *const c_void,
        nNumberOfBytesToWrite: DWORD,
        lpNumberOfBytesWritten: *mut DWORD,
        lpOverlapped: *mut c_void,
    ) -> BOOL;
    pub fn CreateEventW(
        lpEventAttributes: *const c_void,
        bManualReset: BOOL,
        bInitialState: BOOL,
        lpName: LPCWSTR,
    ) -> HANDLE;
    pub fn SetEvent(hEvent: HANDLE) -> BOOL;
    pub fn Sleep(dwMilliseconds: DWORD);
}

#[link(name = "ole32")]
extern "system" {
    pub fn CoInitializeEx(pvReserved: *const c_void, dwCoInit: DWORD) -> HRESULT;
    pub fn CoUninitialize();
    pub fn CoCreateInstance(
        rclsid: *const GUID,
        pUnkOuter: *mut c_void,
        dwClsContext: DWORD,
        riid: *const GUID,
        ppv: *mut *mut c_void,
    ) -> HRESULT;
    pub fn CoTaskMemFree(pv: *mut c_void);
}

#[link(name = "shell32")]
extern "system" {
    pub fn SHGetSpecialFolderLocation(hwnd: HWND, csidl: i32, ppidl: *mut *mut c_void) -> HRESULT;
    pub fn ILCombine(pidl1: *const c_void, pidl2: *const c_void) -> *mut c_void;
    pub fn SHGetNameFromIDList(pidl: *const c_void, sigdnName: u32, ppszName: *mut LPWSTR) -> HRESULT;
}

#[inline]
pub unsafe fn vtable_fn<T: Copy>(obj: *mut c_void, index: usize) -> T {
    let vtable = *(obj as *const *const usize);
    let ptr = *vtable.add(index);
    std::mem::transmute_copy(&ptr)
}

#[inline]
pub unsafe fn com_release(obj: *mut c_void) {
    if !obj.is_null() {
        let release: unsafe extern "system" fn(*mut c_void) -> u32 = vtable_fn(obj, 2);
        release(obj);
    }
}

#[inline]
pub unsafe fn com_query_interface(obj: *mut c_void, riid: *const GUID) -> Option<*mut c_void> {
    if obj.is_null() {
        return None;
    }
    let qi: unsafe extern "system" fn(*mut c_void, *const GUID, *mut *mut c_void) -> HRESULT =
        vtable_fn(obj, 0);
    let mut out = std::ptr::null_mut();
    if qi(obj, riid, &mut out) >= 0 && !out.is_null() {
        Some(out)
    } else {
        None
    }
}

pub fn to_wide_null(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

pub unsafe fn from_wide_ptr(ptr: *const u16) -> String {
    if ptr.is_null() {
        return String::new();
    }
    let mut len = 0usize;
    while *ptr.add(len) != 0 {
        len += 1;
    }
    String::from_utf16_lossy(std::slice::from_raw_parts(ptr, len))
}
