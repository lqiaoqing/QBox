use std::collections::VecDeque;
use std::ffi::c_void;
use std::sync::{Mutex, OnceLock};
use crate::win32::*;

pub enum HookCommand {
    SyncHidden(Vec<String>),
    RestoreAt {
        targets: Vec<String>,
        screen_x: i32,
        screen_y: i32,
    },
    SetBoxHandles(Vec<HWND>),
    SetAllHidden(bool),
    HitTest {
        req_id: String,
        screen_x: i32,
        screen_y: i32,
    },
    Detach,
}

static COMMAND_QUEUE: OnceLock<Mutex<VecDeque<HookCommand>>> = OnceLock::new();
static PIPE_WRITE: OnceLock<Mutex<HANDLE>> = OnceLock::new();
static STOP_EVENT: OnceLock<HANDLE> = OnceLock::new();
static DETACH_DONE_EVENT: OnceLock<HANDLE> = OnceLock::new();

fn queue() -> &'static Mutex<VecDeque<HookCommand>> {
    COMMAND_QUEUE.get_or_init(|| Mutex::new(VecDeque::new()))
}

fn pipe_write_lock() -> &'static Mutex<HANDLE> {
    PIPE_WRITE.get_or_init(|| Mutex::new(INVALID_HANDLE_VALUE))
}

pub fn push_command(cmd: HookCommand, def_view: HWND) {
    if let Ok(mut q) = queue().lock() {
        q.push_back(cmd);
    }
    unsafe {
        if IsWindow(def_view) != 0 {
            PostMessageW(def_view, WM_QBOX_CMD, 0, 0);
        }
    }
}

pub fn pop_all_commands() -> Vec<HookCommand> {
    if let Ok(mut q) = queue().lock() {
        q.drain(..).collect()
    } else {
        Vec::new()
    }
}

pub fn send_line(line: &str) {
    let Ok(guard) = pipe_write_lock().lock() else {
        return;
    };
    let h = *guard;
    if h == INVALID_HANDLE_VALUE || h == 0 {
        return;
    }
    let mut bytes = line.as_bytes().to_vec();
    bytes.push(b'\n');
    let mut written: DWORD = 0;
    unsafe {
        WriteFile(
            h,
            bytes.as_ptr() as *const c_void,
            bytes.len() as DWORD,
            &mut written,
            std::ptr::null_mut(),
        );
    }
}

pub fn signal_stop() {
    if let Some(&ev) = STOP_EVENT.get() {
        if ev != 0 && ev != INVALID_HANDLE_VALUE {
            unsafe { SetEvent(ev); }
        }
    }
}

pub fn signal_detach_done() {
    if let Some(&ev) = DETACH_DONE_EVENT.get() {
        if ev != 0 && ev != INVALID_HANDLE_VALUE {
            unsafe { SetEvent(ev); }
        }
    }
}

pub unsafe fn start_ipc_and_watchdog(
    h_module: HMODULE,
    def_view: HWND,
    qbox_pid: DWORD,
    token: u32,
) -> bool {
    let pipe_name = format!("\\\\.\\pipe\\QBoxDesktopHook_{}_{}", qbox_pid, token);
    let wide_pipe = to_wide_null(&pipe_name);

    let mut pipe = INVALID_HANDLE_VALUE;
    for _ in 0..20 {
        pipe = CreateFileW(
            wide_pipe.as_ptr(),
            GENERIC_READ | GENERIC_WRITE,
            0,
            std::ptr::null(),
            OPEN_EXISTING,
            0,
            0,
        );
        if pipe != INVALID_HANDLE_VALUE && pipe != 0 {
            break;
        }
        Sleep(25);
    }
    if pipe == INVALID_HANDLE_VALUE || pipe == 0 {
        return false;
    }

    if let Ok(mut w) = pipe_write_lock().lock() {
        *w = pipe;
    }

    let stop_ev = CreateEventW(std::ptr::null(), TRUE, FALSE, std::ptr::null());
    let done_ev = CreateEventW(std::ptr::null(), TRUE, FALSE, std::ptr::null());
    let _ = STOP_EVENT.set(stop_ev);
    let _ = DETACH_DONE_EVENT.set(done_ev);

    let qbox_proc = OpenProcess(PROCESS_SYNCHRONIZE, FALSE, qbox_pid);

    // 管道读取线程：只做行解析并投递给 def_view UI 线程，绝不跨线程碰 COM 或 ListView。
    std::thread::spawn(move || {
        let mut buf = [0u8; 4096];
        let mut acc = Vec::<u8>::new();
        loop {
            let mut read: DWORD = 0;
            let ok = ReadFile(
                pipe,
                buf.as_mut_ptr() as *mut c_void,
                buf.len() as DWORD,
                &mut read,
                std::ptr::null_mut(),
            );
            if ok == 0 || read == 0 {
                break;
            }
            acc.extend_from_slice(&buf[..read as usize]);
            while let Some(pos) = acc.iter().position(|&b| b == b'\n') {
                let line_bytes: Vec<u8> = acc.drain(..=pos).collect();
                let line = String::from_utf8_lossy(&line_bytes).trim_end_matches(&['\r', '\n'][..]).to_string();
                if let Some(cmd) = parse_command(&line) {
                    let is_detach = matches!(cmd, HookCommand::Detach);
                    push_command(cmd, def_view);
                    if is_detach {
                        return;
                    }
                }
            }
        }
        // 管道意外断开时触发安全清理。
        push_command(HookCommand::Detach, def_view);
    });

    // 看门狗线程：QBox 主进程退出（正常或强杀）时立即通知 UI 线程还原原位并安全卸载 DLL。
    std::thread::spawn(move || {
        if qbox_proc != 0 && qbox_proc != INVALID_HANDLE_VALUE {
            // 轮询 WaitForSingleObject(stop_ev) / qbox_proc 退出（每 250ms 检查一次或分别等待，简单可靠）。
            loop {
                if WaitForSingleObject(qbox_proc, 250) == WAIT_OBJECT_0 {
                    break;
                }
                if stop_ev != 0 && WaitForSingleObject(stop_ev, 0) == WAIT_OBJECT_0 {
                    break;
                }
            }
            CloseHandle(qbox_proc);
        } else if stop_ev != 0 {
            WaitForSingleObject(stop_ev, INFINITE);
        }

        if IsWindow(def_view) != 0 {
            PostMessageW(def_view, WM_QBOX_DETACH, 0, 0);
            if done_ev != 0 {
                WaitForSingleObject(done_ev, 2000);
            }
        }

        if let Ok(mut w) = pipe_write_lock().lock() {
            let h = *w;
            *w = INVALID_HANDLE_VALUE;
            if h != INVALID_HANDLE_VALUE && h != 0 {
                CloseHandle(h);
            }
        }
        if stop_ev != 0 {
            CloseHandle(stop_ev);
        }
        if done_ev != 0 {
            CloseHandle(done_ev);
        }

        FreeLibraryAndExitThread(h_module, 0);
    });

    send_line("READY");
    true
}

fn parse_command(line: &str) -> Option<HookCommand> {
    if line.is_empty() {
        return None;
    }
    let parts: Vec<&str> = line.split('\t').collect();
    match parts[0] {
        "SYNC_HIDDEN" => {
            let items = parts[1..].iter().map(|s| unescape(s)).filter(|s| !s.is_empty()).collect();
            Some(HookCommand::SyncHidden(items))
        }
        "RESTORE_AT" if parts.len() >= 3 => {
            let sx = parts[1].parse::<i32>().ok()?;
            let sy = parts[2].parse::<i32>().ok()?;
            let items = parts[3..].iter().map(|s| unescape(s)).filter(|s| !s.is_empty()).collect();
            Some(HookCommand::RestoreAt {
                targets: items,
                screen_x: sx,
                screen_y: sy,
            })
        }
        "SET_BOX_HANDLES" => {
            let handles = parts[1..].iter().filter_map(|s| s.parse::<isize>().ok()).collect();
            Some(HookCommand::SetBoxHandles(handles))
        }
        "SET_ALL_HIDDEN" if parts.len() >= 2 => {
            Some(HookCommand::SetAllHidden(parts[1] == "1"))
        }
        "HITTEST" if parts.len() >= 4 => {
            let sx = parts[2].parse::<i32>().ok()?;
            let sy = parts[3].parse::<i32>().ok()?;
            Some(HookCommand::HitTest {
                req_id: parts[1].to_string(),
                screen_x: sx,
                screen_y: sy,
            })
        }
        "DETACH" => Some(HookCommand::Detach),
        _ => None,
    }
}

pub fn escape(s: &str) -> String {
    s.replace('\\', "\\\\")
        .replace('\t', "\\t")
        .replace('\n', "\\n")
        .replace('\r', "\\r")
}

fn unescape(s: &str) -> String {
    let mut out = String::with_capacity(s.len());
    let mut chars = s.chars();
    while let Some(ch) = chars.next() {
        if ch == '\\' {
            match chars.next() {
                Some('t') => out.push('\t'),
                Some('n') => out.push('\n'),
                Some('r') => out.push('\r'),
                Some('\\') => out.push('\\'),
                Some(other) => {
                    out.push('\\');
                    out.push(other);
                }
                None => out.push('\\'),
            }
        } else {
            out.push(ch);
        }
    }
    out
}
