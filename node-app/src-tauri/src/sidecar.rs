use serde::Serialize;
use serde_json::{json, Value};
use std::io::{BufRead, BufReader, Write};
use std::path::PathBuf;
use std::process::{Child, ChildStdin, Command, Stdio};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};
use tauri::{AppHandle, Emitter, Manager};
use tauri_plugin_notification::NotificationExt;

const MAX_RECENT_LOGS: usize = 100;

#[derive(Debug, Clone, Serialize, Default)]
#[serde(rename_all = "camelCase")]
pub struct BridgeSnapshot {
    pub latest_status: Option<Value>,
    pub latest_policy: Option<Value>,
    pub pending_approvals: Vec<Value>,
    pub recent_logs: Vec<String>,
    pub sidecar_running: bool,
    pub sidecar_error: Option<String>,
    pub pending_deep_link: Option<String>,
}

struct SidecarState {
    child: Option<Child>,
    stdin: Option<ChildStdin>,
    shutting_down: bool,
    snapshot: BridgeSnapshot,
}

impl Default for SidecarState {
    fn default() -> Self {
        Self {
            child: None,
            stdin: None,
            shutting_down: false,
            snapshot: BridgeSnapshot::default(),
        }
    }
}

pub struct SidecarManager {
    inner: Arc<Mutex<SidecarState>>,
}

impl SidecarManager {
    pub fn new() -> Self {
        Self {
            inner: Arc::new(Mutex::new(SidecarState::default())),
        }
    }

    pub fn snapshot(&self) -> BridgeSnapshot {
        self.inner
            .lock()
            .map(|s| s.snapshot.clone())
            .unwrap_or_default()
    }

    pub fn set_pending_deep_link(&self, url: String) {
        if let Ok(mut s) = self.inner.lock() {
            s.snapshot.pending_deep_link = Some(url);
        }
    }

    pub fn take_pending_deep_link(&self) -> Option<String> {
        self.inner
            .lock()
            .ok()
            .and_then(|mut s| s.snapshot.pending_deep_link.take())
    }

    pub fn spawn(&self, app: AppHandle) {
        {
            let mut state = match self.inner.lock() {
                Ok(s) => s,
                Err(_) => return,
            };
            if state.snapshot.sidecar_running && state.child.is_some() {
                return;
            }
            state.shutting_down = false;
            state.snapshot.sidecar_error = None;
            state.snapshot.pending_approvals.clear();
        }

        let bin = resolve_sidecar_path();
        let mut cmd = Command::new(&bin);
        cmd.args(["run", "--ui-bridge"])
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped());

        #[cfg(windows)]
        {
            use std::os::windows::process::CommandExt;
            const CREATE_NO_WINDOW: u32 = 0x0800_0000;
            cmd.creation_flags(CREATE_NO_WINDOW);
        }

        let mut child = match cmd.spawn() {
            Ok(c) => c,
            Err(err) => {
                let msg = format!(
                    "Could not start meshstead-node ({}): {err}",
                    bin.display()
                );
                if let Ok(mut state) = self.inner.lock() {
                    state.snapshot.sidecar_running = false;
                    state.snapshot.sidecar_error = Some(msg.clone());
                    push_log(&mut state.snapshot.recent_logs, msg.clone());
                }
                let _ = app.emit("sidecar-state", false);
                let _ = app.emit(
                    "bridge-event",
                    json!({ "type": "log", "message": msg }),
                );
                return;
            }
        };

        let stdin = child.stdin.take();
        let stdout = child.stdout.take();
        let stderr = child.stderr.take();

        if let Ok(mut state) = self.inner.lock() {
            state.child = Some(child);
            state.stdin = stdin;
            state.snapshot.sidecar_running = true;
            state.snapshot.sidecar_error = None;
        }
        let _ = app.emit("sidecar-state", true);

        if let Some(stdout) = stdout {
            let inner = Arc::clone(&self.inner);
            let app_clone = app.clone();
            std::thread::spawn(move || {
                let reader = BufReader::new(stdout);
                for line in reader.lines() {
                    let line = match line {
                        Ok(l) => l,
                        Err(_) => break,
                    };
                    if line.trim().is_empty() {
                        continue;
                    }
                    let val: Value = match serde_json::from_str(&line) {
                        Ok(v) => v,
                        Err(_) => continue,
                    };

                    let mut tooltip_to_set: Option<String> = None;
                    let mut notify_summary: Option<String> = None;

                    if let Ok(mut state) = inner.lock() {
                        match val.get("type").and_then(|v| v.as_str()).unwrap_or("") {
                            "status" => {
                                state.snapshot.latest_status = Some(val.clone());
                                tooltip_to_set = Some(format_tray_tooltip(&val));
                            }
                            "policy" => {
                                state.snapshot.latest_policy = Some(val.clone());
                            }
                            "approval_requested" => {
                                if let Some(approval) = val.get("approval").cloned() {
                                    let approval_id = approval
                                        .get("approvalId")
                                        .and_then(|v| v.as_str())
                                        .unwrap_or("")
                                        .to_string();
                                    if !approval_id.is_empty()
                                        && !state.snapshot.pending_approvals.iter().any(|a| {
                                            a.get("approvalId").and_then(|v| v.as_str())
                                                == Some(approval_id.as_str())
                                        })
                                    {
                                        state.snapshot.pending_approvals.push(approval.clone());
                                    }
                                    let summary = approval
                                        .get("summary")
                                        .and_then(|v| v.as_str())
                                        .unwrap_or("A paired agent requested local approval.")
                                        .to_string();
                                    notify_summary = Some(summary);
                                    tooltip_to_set =
                                        Some("Meshstead Node — Approval needed".to_string());
                                }
                            }
                            "approval_resolved" => {
                                if let Some(id) =
                                    val.get("approvalId").and_then(|v| v.as_str())
                                {
                                    state.snapshot.pending_approvals.retain(|a| {
                                        a.get("approvalId").and_then(|v| v.as_str()) != Some(id)
                                    });
                                }
                                if let Some(status_ev) = state.snapshot.latest_status.as_ref() {
                                    tooltip_to_set = Some(format_tray_tooltip(status_ev));
                                }
                            }
                            "log" => {
                                if let Some(msg) = val.get("message").and_then(|v| v.as_str()) {
                                    push_log(&mut state.snapshot.recent_logs, msg.to_string());
                                }
                            }
                            _ => {}
                        }
                    }

                    if let Some(tooltip) = tooltip_to_set {
                        if let Some(tray) = app_clone.tray_by_id("main-tray") {
                            let _ = tray.set_tooltip(Some(&tooltip));
                        }
                    }

                    if let Some(summary) = notify_summary {
                        show_main_window(&app_clone);
                        let _ = app_clone
                            .notification()
                            .builder()
                            .title("Meshstead Node — Approval needed")
                            .body(&summary)
                            .show();
                    }

                    let _ = app_clone.emit("bridge-event", val);
                }

                let mut unexpected_exit = false;
                if let Ok(mut state) = inner.lock() {
                    if let Some(mut child) = state.child.take() {
                        let _ = child.try_wait();
                    }
                    state.stdin = None;
                    state.snapshot.sidecar_running = false;
                    if !state.shutting_down {
                        unexpected_exit = true;
                        let msg = "meshstead-node service exited unexpectedly.".to_string();
                        state.snapshot.sidecar_error = Some(msg.clone());
                        push_log(&mut state.snapshot.recent_logs, msg);
                    }
                }

                if unexpected_exit {
                    let _ = app_clone.emit("sidecar-state", false);
                    let _ = app_clone.emit(
                        "bridge-event",
                        json!({
                            "type": "log",
                            "message": "meshstead-node service exited unexpectedly."
                        }),
                    );
                }
            });
        }

        if let Some(stderr) = stderr {
            let inner = Arc::clone(&self.inner);
            let app_clone = app;
            std::thread::spawn(move || {
                let reader = BufReader::new(stderr);
                for line in reader.lines() {
                    let line = match line {
                        Ok(l) => l,
                        Err(_) => break,
                    };
                    if line.trim().is_empty() {
                        continue;
                    }
                    let msg = format!("[stderr] {line}");
                    if let Ok(mut state) = inner.lock() {
                        push_log(&mut state.snapshot.recent_logs, msg.clone());
                    }
                    let _ = app_clone.emit(
                        "bridge-event",
                        json!({ "type": "log", "message": msg }),
                    );
                }
            });
        }
    }

    pub fn send_command(&self, cmd: &Value) -> Result<(), String> {
        let mut line = serde_json::to_string(cmd)
            .map_err(|e| format!("Failed to serialize command: {e}"))?;
        line.push('\n');

        let mut state = self
            .inner
            .lock()
            .map_err(|_| "Sidecar state lock poisoned.".to_string())?;
        let stdin = state
            .stdin
            .as_mut()
            .ok_or_else(|| "meshstead-node service is not running.".to_string())?;
        stdin
            .write_all(line.as_bytes())
            .and_then(|_| stdin.flush())
            .map_err(|e| format!("Failed to write command to meshstead-node: {e}"))?;
        Ok(())
    }

    pub fn shutdown(&self) {
        let mut child_opt: Option<Child> = None;
        if let Ok(mut state) = self.inner.lock() {
            state.shutting_down = true;
            state.snapshot.sidecar_running = false;
            if let Some(mut stdin) = state.stdin.take() {
                let _ = stdin.write_all(b"{\"type\":\"shutdown\"}\n");
                let _ = stdin.flush();
                drop(stdin);
            }
            child_opt = state.child.take();
        }

        if let Some(mut child) = child_opt {
            let deadline = Instant::now() + Duration::from_millis(1500);
            loop {
                match child.try_wait() {
                    Ok(Some(_)) => break,
                    Ok(None) if Instant::now() < deadline => {
                        std::thread::sleep(Duration::from_millis(50));
                    }
                    _ => {
                        let _ = child.kill();
                        let _ = child.wait();
                        break;
                    }
                }
            }
        }
    }
}

pub fn show_main_window(app: &AppHandle) {
    if let Some(win) = app.get_webview_window("main") {
        let _ = win.unminimize();
        let _ = win.show();
        let _ = win.set_focus();
    }
}

fn push_log(logs: &mut Vec<String>, msg: String) {
    logs.push(msg);
    if logs.len() > MAX_RECENT_LOGS {
        let excess = logs.len() - MAX_RECENT_LOGS;
        logs.drain(0..excess);
    }
}

fn format_tray_tooltip(status_ev: &Value) -> String {
    let status = status_ev.get("status");
    let pending = status
        .and_then(|s| s.get("pendingApprovals"))
        .and_then(|v| v.as_u64())
        .unwrap_or(0);
    if pending > 0 {
        return format!("Meshstead Node — {pending} approval(s) needed");
    }

    let state_str = status
        .and_then(|s| s.get("state"))
        .and_then(|v| v.as_str())
        .unwrap_or("unknown");
    let device_name = status
        .and_then(|s| s.get("deviceName"))
        .and_then(|v| v.as_str());

    match (state_str, device_name) {
        ("connected", Some(name)) => format!("Meshstead Node — Connected ({name})"),
        ("connected", None) => "Meshstead Node — Connected".to_string(),
        ("unpaired", _) => "Meshstead Node — Not paired".to_string(),
        (other, _) => format!("Meshstead Node — {other}"),
    }
}

fn resolve_sidecar_path() -> PathBuf {
    if let Some(env_bin) = std::env::var_os("MESHSTEAD_NODE_BIN") {
        let candidate = PathBuf::from(env_bin);
        if candidate.is_file() {
            return candidate;
        }
    }

    let candidate_names = [
        "meshstead-node.exe",
        "meshstead-node",
        "meshstead-node-x86_64-pc-windows-msvc.exe",
        "meshstead-node-aarch64-pc-windows-msvc.exe",
        "meshstead-node-aarch64-apple-darwin",
        "meshstead-node-x86_64-apple-darwin",
        "meshstead-node-x86_64-unknown-linux-gnu",
        "meshstead-node-aarch64-unknown-linux-gnu",
    ];

    if let Ok(exe) = std::env::current_exe() {
        if let Some(dir) = exe.parent() {
            for name in candidate_names {
                let p = dir.join(name);
                if p.is_file() {
                    return p;
                }
            }
        }
    }

    let dev_binaries = PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("binaries");
    for name in candidate_names {
        let p = dev_binaries.join(name);
        if p.is_file() {
            return p;
        }
    }

    PathBuf::from("meshstead-node")
}
