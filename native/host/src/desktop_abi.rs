//! ABI v1. Buffers are borrowed only for the duration of a call or callback.
use crate::{commands, ipc::IpcError, sidecar::SupervisorHandle};
use serde::Deserialize;
use serde_json::{json, Value};
use std::sync::{
    atomic::{AtomicBool, Ordering},
    Arc, RwLock,
};

type Receiver = extern "C" fn(*const u8, usize);
const ABI_VERSION: u32 = 1;
static OPEN: AtomicBool = AtomicBool::new(false);

pub struct DesktopHost {
    supervisor: SupervisorHandle,
    event: Arc<RwLock<Option<Receiver>>>,
    closing: AtomicBool,
}

#[derive(Deserialize)]
#[serde(tag = "op", rename_all = "snake_case", deny_unknown_fields)]
enum Call {
    Start,
    Stop,
    Status,
    Diagnostics,
    PickImage {
        session_id: String,
    },
    PickTextOutput { session_id: String, mode: crate::text_output::Mode },
    DiscardTextOutput { session_id: String, output_token: String },
    SelectExecution {
        session_id: String,
        execution_id: Option<String>,
    },
    SelectionRegion {
        session_id: String,
        selection_id: String,
        a: (f64, f64),
        b: (f64, f64),
        origin: (i64, i64),
        scale: f64,
    },
    Request {
        session_id: Option<String>,
        id: String,
        command: String,
        params: Value,
    },
    Cancel {
        session_id: Option<String>,
        request_id: String,
    },
    InspectDataRoot {
        source_path: String,
    },
    ScheduleDataMigration {
        source_path: Option<String>,
    },
    ConsumeMigrationNotice {
        consume: Option<bool>,
    },
}

impl DesktopHost {
    fn dispatch(&self, bytes: &[u8]) -> Result<Value, IpcError> {
        let call = serde_json::from_slice::<crate::ipc::strict_json::StrictValue>(bytes)
            .and_then(|v| serde_json::from_value(v.0))
            .map_err(|e| IpcError::new("INVALID_PARAMS", &e.to_string(), false))?;
        let run = &self.supervisor;
        match call {
            Call::Start => {
                let before = run.status();
                if matches!(
                    before.state,
                    crate::sidecar::EngineState::Idle | crate::sidecar::EngineState::Exited
                ) {
                    end_selection();
                }
                let state = commands::engine_start(run)
                    .map_err(|e| IpcError::new(&e.code, &e.message, e.retryable))?;
                if crate::desktop_windows::attached() && state.session_id != before.session_id {
                    crate::hotkey::initialize_session(run);
                }
                Ok(json!(run.status()))
            }
            Call::SelectExecution {
                session_id,
                execution_id,
            } => {
                run.session_router(Some(&session_id))?;
                crate::hotkey::select(&session_id, execution_id);
                Ok(json!({"ok":true}))
            }
            Call::Stop => {
                stop_input();
                crate::hotkey::clear();
                end_selection();
                Ok(json!(run.stop("engine_stopping")))
            }
            Call::Status => Ok(json!(commands::engine_status(run))),
            Call::Diagnostics => Ok(json!(commands::engine_diagnostics(run))),
            Call::PickImage { session_id } => {
                run.session_router(Some(&session_id))?;
                let picked = crate::desktop_windows::pick_image(&session_id)?;
                run.session_router(Some(&session_id))?;
                Ok(picked)
            }
            Call::PickTextOutput { session_id, mode } => {
                run.session_router(Some(&session_id))?;
                let picked = crate::desktop_windows::pick_text_output(&session_id, mode)?;
                run.session_router(Some(&session_id))?;
                Ok(picked)
            }
            Call::DiscardTextOutput { session_id, output_token } => {
                run.session_router(Some(&session_id))?;
                crate::text_output::discard(&session_id, &output_token)
            }
            Call::SelectionRegion {
                session_id,
                selection_id,
                a,
                b,
                origin,
                scale,
            } => {
                run.session_router(Some(&session_id))?;
                let manager = crate::selection::shared_manager()
                    .ok_or_else(|| IpcError::capability_denied("start_selection_mode"))?;
                let mut lock = manager.lock().unwrap_or_else(|p| p.into_inner());
                lock.report_region(&selection_id, a, b, origin, scale)
            }
            Call::Request {
                session_id,
                id,
                command,
                params,
            } => {
                if command == "stop_script" {
                    if let Some(root) = params["execution_id"].as_str() {
                        crate::measurements::mark("stop_received", root);
                    }
                }
                let router = run.session_router(session_id.as_deref())?;
                let submit = || router.request(&id, &command, params.clone());
                if crate::desktop_windows::attached()
                    && (command == "reset_config"
                        || (command == "update_config" && params["patch"].get("hotkeys").is_some()))
                {
                    crate::hotkey::configure(run, &command, &params, submit)
                } else if let Some(root) = params["execution_id"].as_str().filter(|_| {
                    matches!(
                        command.as_str(),
                        "stop_script" | "pause_script" | "resume_script" | "continue_execution"
                            | "step_into" | "step_over" | "step_out"
                    )
                }) {
                    crate::hotkey::with_control(&command, root, submit)
                } else {
                    submit()
                }
            }
            Call::Cancel {
                session_id,
                request_id,
            } => run
                .session_router(session_id.as_deref())?
                .cancel(&request_id),
            Call::InspectDataRoot { source_path } => {
                let active = crate::sidecar::resolve_data_dir();
                crate::portable::inspect_data_root_for_ui(&active, &source_path)
                    .map_err(|err| IpcError::new(err.code, &err.message, err.retryable))
            }
            Call::ScheduleDataMigration { source_path } => {
                let active = crate::sidecar::resolve_data_dir();
                crate::portable::schedule_data_migration(&active, source_path.as_deref())
                    .map_err(|err| IpcError::new(err.code, &err.message, err.retryable))
            }
            Call::ConsumeMigrationNotice { consume } => {
                let active = crate::sidecar::resolve_data_dir();
                crate::portable::consume_migration_notice(&active, consume.unwrap_or(true))
                    .map_err(|err| IpcError::new(err.code, &err.message, err.retryable))
            }
        }
    }
}

fn stop_input() {
    crate::recording::clear();
    crate::text_output::end();
    if let Some(g) = crate::input::shared_gate() {
        g.close_all("desktop_exit");
        crate::input::release_closed();
    }
}

fn end_selection() {
    if let Some(manager) = crate::selection::shared_manager() {
        manager
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .end_session();
    }
}

#[no_mangle]
pub unsafe extern "C" fn st_host_attach_window(
    host: *const DesktopHost,
    callback: Option<crate::desktop_windows::WindowCallback>,
) -> i32 {
    match (host.as_ref(), callback) {
        (Some(host), Some(cb)) if !host.closing.load(Ordering::Acquire) => {
            crate::desktop_windows::attach(cb);
            0
        }
        _ => -1,
    }
}

#[no_mangle]
pub extern "C" fn st_host_abi_version() -> u32 {
    ABI_VERSION
}

static OPEN_ERROR: std::sync::Mutex<String> = std::sync::Mutex::new(String::new());

fn set_open_error(message: String) {
    *OPEN_ERROR.lock().unwrap_or_else(|e| e.into_inner()) = message;
}

fn resolve_startup_root() -> Result<(std::path::PathBuf, bool, Option<std::path::PathBuf>), String> {
    #[cfg(not(debug_assertions))]
    {
        let exe = std::env::current_exe().map_err(|e| e.to_string())?;
        let exe_dir = exe.parent().ok_or("无法定位应用目录")?.to_path_buf();
        let (dir, portable) = crate::portable::determine_root(&exe_dir)?;
        let weights = exe_dir.join("resources").join("weights");
        Ok((dir, portable, weights.is_dir().then_some(weights)))
    }
    #[cfg(debug_assertions)]
    {
        Ok((crate::sidecar::resolve_data_dir(), false, None))
    }
}

fn prepare_startup_root(
    dir: &std::path::Path,
    portable: bool,
    weights: Option<&std::path::Path>,
) -> Result<(), String> {
    crate::portable::apply_pending_migration(dir, portable, weights)?;
    if portable {
        crate::portable::ensure_portable_layout(dir)?;
    }
    Ok(())
}

#[no_mangle]
pub extern "C" fn st_host_open_error(event: Option<Receiver>) {
    if let Some(send) = event {
        let error = OPEN_ERROR.lock().unwrap_or_else(|e| e.into_inner());
        if let Ok(bytes) = serde_json::to_vec(&*error) {
            send(bytes.as_ptr(), bytes.len());
        }
    }
}

#[no_mangle]
pub extern "C" fn st_host_confirm_migration_recovery(restore_backup: i32, reply: Option<Receiver>) -> i32 {
    let Some(send) = reply else {
        return -1;
    };
    let res = resolve_startup_root()
        .map_err(|e| IpcError::new("STORAGE_ERROR", &e, false))
        .and_then(|(dir, _, _)| {
            crate::portable::confirm_migration_recovery(&dir, restore_backup != 0)
                .map_err(|err| IpcError::new(err.code, &err.message, err.retryable))
        });
    let frame = match res {
        Ok(data) => serde_json::json!({ "success": true, "data": data }),
        Err(err) => serde_json::json!({
            "success": false,
            "error": { "code": err.code, "message": err.message, "retryable": err.retryable }
        }),
    };
    let Ok(bytes) = serde_json::to_vec(&frame) else {
        return -1;
    };
    send(bytes.as_ptr(), bytes.len());
    0
}

#[no_mangle]
pub extern "C" fn st_host_open(version: u32, event: Option<Receiver>) -> *mut DesktopHost {
    if version != ABI_VERSION || event.is_none() || OPEN.swap(true, Ordering::AcqRel) {
        return std::ptr::null_mut();
    }
    set_open_error(String::new());
    let prepared = resolve_startup_root().and_then(|(dir, portable, weights)| {
        prepare_startup_root(&dir, portable, weights.as_deref())?;
        Ok((dir, portable))
    });
    match prepared {
        Ok((dir, portable)) => {
            #[cfg(not(debug_assertions))]
            {
                crate::sidecar::set_app_local_data_dir(dir);
                if portable {
                    crate::sidecar::enable_portable();
                }
            }
            #[cfg(debug_assertions)]
            let _ = (dir, portable);
        }
        Err(message) => {
            set_open_error(message);
            OPEN.store(false, Ordering::Release);
            return std::ptr::null_mut();
        }
    }
    let supervisor = SupervisorHandle::new();
    let event = Arc::new(RwLock::new(event));
    let sink = Arc::clone(&event);
    supervisor.set_event_emitter(Arc::new(move |_, envelope| {
        let callback = sink.read().unwrap_or_else(|p| p.into_inner());
        if let Some(send) = *callback {
            if let Ok(bytes) = serde_json::to_vec(envelope) {
                send(bytes.as_ptr(), bytes.len());
            }
        }
    }));
    Box::into_raw(Box::new(DesktopHost {
        supervisor,
        event,
        closing: AtomicBool::new(false),
    }))
}

/// The caller keeps the handle and input buffer alive until this call returns.
#[no_mangle]
pub unsafe extern "C" fn st_host_call(
    host: *const DesktopHost,
    data: *const u8,
    len: usize,
    respond: Option<Receiver>,
) -> i32 {
    let (Some(host), Some(respond)) = (host.as_ref(), respond) else {
        return -1;
    };
    if data.is_null() || len == 0 || len > crate::ipc::types::MAX_FRAME_BYTES {
        return -1;
    }
    let result = if host.closing.load(Ordering::Acquire) {
        Err(IpcError::engine_unavailable("桌面宿主正在退出"))
    } else {
        host.dispatch(std::slice::from_raw_parts(data, len))
    };
    let reply = match result {
        Ok(data) => json!({"success": true, "data": data}),
        Err(error) => json!({"success": false, "error": error}),
    };
    match serde_json::to_vec(&reply) {
        Ok(bytes) => {
            respond(bytes.as_ptr(), bytes.len());
            0
        }
        Err(_) => -2,
    }
}

#[no_mangle]
pub unsafe extern "C" fn st_host_begin_close(host: *const DesktopHost) {
    if let Some(host) = host.as_ref() {
        host.closing.store(true, Ordering::Release);
        stop_input();
        crate::hotkey::shutdown();
        end_selection();
        crate::desktop_windows::detach();
        host.event.write().unwrap_or_else(|p| p.into_inner()).take();
        host.supervisor.shutdown_sync("desktop_exit");
    }
}

/// Called exactly once, after all st_host_call invocations on this handle return.
#[no_mangle]
pub unsafe extern "C" fn st_host_close(host: *mut DesktopHost) {
    if host.is_null() {
        return;
    }
    let host = Box::from_raw(host);
    stop_input();
    crate::hotkey::shutdown();
    crate::desktop_windows::detach();
    // Taking the writer lock drains any callback still copying its borrowed bytes.
    host.event.write().unwrap_or_else(|p| p.into_inner()).take();
    host.supervisor.shutdown_sync("desktop_exit");
    drop(host);
    OPEN.store(false, Ordering::Release);
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn prepare_startup_root_blocks_empty_layout_when_recovery_pending_or_locked() {
        let workspace = std::env::temp_dir().join(uuid::Uuid::new_v4().to_string());
        let kit = workspace.join("kit");
        let data = kit.join("data");
        std::fs::create_dir_all(&kit).unwrap();

        let rec_file = kit.join(".data.migration-recovery.json");
        std::fs::write(&rec_file, b"{}").unwrap();
        let err = prepare_startup_root(&data, true, None).unwrap_err();
        assert!(err.contains("[MIGRATION_RECOVERY_REQUIRED]"));
        assert!(!data.exists(), "must not create empty portable layout when recovery is pending");

        let nested_new = workspace.join("brand-new-parent").join("nested").join("data");
        prepare_startup_root(&nested_new, true, None).unwrap();
        assert!(nested_new.join("portable-layout.json").is_file());

        std::fs::remove_dir_all(workspace).unwrap();
    }
}
