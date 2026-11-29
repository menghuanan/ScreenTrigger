//! Release data-root selection, portable integrity verification, and controlled cold migration.
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use sha2::{Digest, Sha256};
use std::collections::HashSet;
use std::fs::{self, File, OpenOptions};
use std::io::{Read, Write};
use std::path::{Component, Path, PathBuf};

#[cfg_attr(not(test), allow(dead_code))]
pub const MARKER: &str = "ScreenTrigger.portable.json";
const COMPACT_METADATA: &str = "resources/manifest";
const COMPACT_HOST: &str = "resources/ui/screen_trigger_lib.dll";
const LAYOUT: &[u8] = b"{\"format\":1,\"data\":\"data\"}";

#[derive(Deserialize)]
struct Marker { format: u32, version: String, mode: String, data: String, core_sha256: String }

#[derive(Deserialize)]
struct Entry { path: String, bytes: u64, sha256: String }

#[derive(Serialize, Deserialize)]
struct PendingMigration {
    source_path: String,
    scheduled_at: String,
}

#[derive(Debug, Clone)]
pub struct PortableError {
    pub code: &'static str,
    pub message: String,
    pub retryable: bool,
}

impl PortableError {
    fn new(code: &'static str, message: impl Into<String>, retryable: bool) -> Self {
        Self { code, message: message.into(), retryable }
    }

    fn invalid_params(message: impl Into<String>) -> Self {
        Self::new("INVALID_PARAMS", message, false)
    }

    fn storage(message: impl Into<String>) -> Self {
        Self::new("STORAGE_ERROR", message, true)
    }

    fn busy(message: impl Into<String>) -> Self {
        Self::new("BUSY", message, true)
    }

    fn from_tool_code(code: Option<&str>, message: String) -> Self {
        match code.unwrap_or("INVALID_PARAMS") {
            "DATA_CORRUPT" => Self::new("DATA_CORRUPT", message, false),
            "SCHEMA_UNSUPPORTED" => Self::new("SCHEMA_UNSUPPORTED", message, false),
            "RESOURCE_LIMIT" => Self::new("RESOURCE_LIMIT", message, false),
            "CONFLICT" => Self::new("CONFLICT", message, false),
            "BUSY" => Self::new("BUSY", message, true),
            "IN_USE" => Self::new("IN_USE", message, true),
            "STORAGE_ERROR" => Self::new("STORAGE_ERROR", message, true),
            _ => Self::new("INVALID_PARAMS", message, false),
        }
    }
}

impl From<PortableError> for String {
    fn from(err: PortableError) -> Self {
        err.message
    }
}

#[derive(Deserialize)]
struct PythonToolEnvelope {
    ok: bool,
    result: Option<Value>,
    code: Option<String>,
    error: Option<String>,
}

fn regular(path: &Path) -> Result<fs::Metadata, String> {
    let m = fs::symlink_metadata(path).map_err(|e| format!("{}: {e}", path.display()))?;
    reject_links(path, &m)?;
    Ok(m)
}

fn reject_links(path: &Path, m: &fs::Metadata) -> Result<(), String> {
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        if m.file_attributes() & 0x400 != 0 { return Err(format!("不接受重解析路径 {}", path.display())); }
    }
    if m.file_type().is_symlink() { return Err(format!("不接受链接 {}", path.display())); }
    Ok(())
}

fn plain_parents(path: &Path, checked: &mut HashSet<PathBuf>) -> Result<(), String> {
    if checked.contains(path) { return Ok(()); }
    if let Some(parent) = path.parent() { plain_parents(parent, checked)?; }
    if !regular(path)?.is_dir() { return Err(format!("不是目录 {}", path.display())); }
    checked.insert(path.to_owned());
    Ok(())
}

fn check_files<'a>(root: &Path, entries: impl Iterator<Item = &'a Entry>) -> Result<(), String> {
    let mut checked = HashSet::new();
    let mut buffer = vec![0; 256 * 1024];
    for entry in entries {
        let relative = Path::new(&entry.path);
        if relative.components().any(|p| !matches!(p, Component::Normal(_))) || entry.path.contains(':')
            || entry.path.contains('\\') || entry.path.is_empty() {
            return Err(format!("清单相对路径无效 {}", entry.path));
        }
        let path = root.join(relative);
        plain_parents(path.parent().unwrap(), &mut checked)?;
        let mut options = OpenOptions::new();
        options.read(true);
        #[cfg(windows)]
        {
            use std::os::windows::fs::OpenOptionsExt;
            options.custom_flags(0x00200000); // FILE_FLAG_OPEN_REPARSE_POINT
        }
        #[cfg(not(windows))]
        regular(&path)?;
        let mut file = options.open(&path).map_err(|e| format!("{}: {e}", path.display()))?;
        let info = file.metadata().map_err(|e| format!("{}: {e}", path.display()))?;
        reject_links(&path, &info)?;
        if !info.is_file() || info.len() != entry.bytes { return Err(format!("核心文件长度不符 {}", entry.path)); }
        let mut hash = Sha256::new();
        loop {
            let count = file.read(&mut buffer).map_err(|e| e.to_string())?;
            if count == 0 { break; }
            hash.update(&buffer[..count]);
        }
        if format!("{:x}", hash.finalize()) != entry.sha256 { return Err(format!("核心文件哈希不符 {}", entry.path)); }
    }
    Ok(())
}

fn verify(root: &Path, metadata: &Path, marker: &Marker, native_host: &str) -> Result<(), String> {
    let inventory = metadata.join("portable-core.json");
    regular(&inventory)?;
    let raw = fs::read(inventory).map_err(|e| e.to_string())?;
    if format!("{:x}", Sha256::digest(&raw)) != marker.core_sha256 { return Err("便携核心文件清单哈希不符".into()); }
    let entries: Vec<Entry> = serde_json::from_slice(&raw).map_err(|e| e.to_string())?;
    for required in ["ScreenTrigger.exe", native_host, "resources/python/python.exe", "resources/backend/main.py"] {
        if !entries.iter().any(|e| e.path == required) { return Err(format!("核心清单缺少 {required}")); }
    }
    std::thread::scope(|scope| {
        let workers = std::thread::available_parallelism().map_or(4, usize::from).clamp(4, 32)
            .min(entries.len().div_ceil(32));
        let checks: Vec<_> = (0..workers).map(|index| {
            let group = entries.chunks(32).skip(index).step_by(workers).flatten();
            scope.spawn(move || check_files(root, group))
        }).collect();
        for job in checks { job.join().map_err(|_| "核心文件校验线程中止".to_string())??; }
        Ok(())
    })
}

fn writable(dir: &Path) -> Result<(), String> {
    let test = dir.join(format!(".write-{}.tmp", uuid::Uuid::new_v4()));
    let mut options = OpenOptions::new();
    options.create_new(true).write(true);
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        options.custom_flags(0x04000000); // FILE_FLAG_DELETE_ON_CLOSE
    }
    let file = options.open(&test).map_err(|e| format!("{} 不可写。请将整个便携目录复制到可写的本地目录后重试。{e}", dir.display()))?;
    drop(file);
    #[cfg(not(windows))]
    fs::remove_file(test).map_err(|e| e.to_string())?;
    Ok(())
}

#[cfg(windows)]
fn local_volume(path: &Path) -> Result<(), String> {
    use std::ffi::{OsStr, OsString};
    use std::os::windows::ffi::{OsStrExt, OsStringExt};
    use std::path::Prefix;
    #[link(name = "kernel32")]
    extern "system" {
        fn GetVolumePathNameW(name: *const u16, root: *mut u16, capacity: u32) -> i32;
        fn GetDriveTypeW(root: *const u16) -> u32;
        fn QueryDosDeviceW(name: *const u16, target: *mut u16, capacity: u32) -> u32;
    }
    fn wide(name: &OsStr) -> Vec<u16> { name.encode_wide().chain(Some(0)).collect() }
    fn local(path: &Path) -> bool {
        let mut volume = vec![0u16; 32768];
        unsafe {
            GetVolumePathNameW(wide(path.as_os_str()).as_ptr(), volume.as_mut_ptr(), volume.len() as u32) != 0
                && matches!(GetDriveTypeW(volume.as_ptr()), 2 | 3 | 6)
        }
    }
    if local(path) { return Ok(()); }
    let refused = "请将整个便携目录复制到本地可写磁盘或移动磁盘。";
    let Some(Component::Prefix(prefix)) = path.components().next() else { return Err(refused.into()); };
    let letter = match prefix.kind() {
        Prefix::Disk(c) | Prefix::VerbatimDisk(c) if path.parent().is_none() => c,
        _ => return Err(refused.into())
    };
    let device = [letter as u16, b':' as u16, 0];
    let mut targets = vec![0u16; 32768];
    if unsafe { QueryDosDeviceW(device.as_ptr(), targets.as_mut_ptr(), targets.len() as u32) } == 0 { return Err(refused.into()); }
    let first = &targets[..targets.iter().position(|c| *c == 0).unwrap_or(targets.len())];
    let Some(target) = first.strip_prefix(&[92, 63, 63, 92]) else { return Err(refused.into()); };
    let target = PathBuf::from(OsString::from_wide(target));
    if !target.is_absolute() || !matches!(target.components().next(), Some(Component::Prefix(p)) if matches!(p.kind(), Prefix::Disk(_))) {
        return Err(refused.into());
    }
    plain_parents(&target, &mut HashSet::new())?;
    let physical = fs::canonicalize(&target).map_err(|e| e.to_string())?;
    if !local(&physical) { return Err(refused.into()); }
    Ok(())
}

/// Validates portable integrity or reads installed `data-root.txt` without creating/locking `data/`.
pub fn determine_root(exe_root: &Path) -> Result<(PathBuf, bool), String> {
    let compact_metadata = exe_root.join(COMPACT_METADATA);
    let compact = compact_metadata.join(MARKER).try_exists().map_err(|e| e.to_string())?
        || exe_root.join("resources/ui").try_exists().map_err(|e| e.to_string())?;
    let metadata = if compact { compact_metadata.as_path() } else { exe_root };
    let marker_file = metadata.join(MARKER);
    if !compact && !marker_file.try_exists().map_err(|e| e.to_string())? {
        let installed = fs::read_to_string(exe_root.join("data-root.txt"))
            .map_err(|_| "缺少便携清单或安装数据绑定，请重新完整解压或修复安装。".to_string())?;
        let path = PathBuf::from(installed.trim());
        if !path.is_absolute() { return Err("安装数据绑定须为绝对路径".into()); }
        return Ok((path, false));
    }
    #[cfg(windows)]
    local_volume(exe_root)?;
    plain_parents(metadata, &mut HashSet::new())?;
    regular(&marker_file)?;
    let marker: Marker = serde_json::from_slice(&fs::read(marker_file).map_err(|e| e.to_string())?)
        .map_err(|e| format!("便携清单损坏：{e}"))?;
    let (format, native_host) = if compact { (2, COMPACT_HOST) } else { (1, "screen_trigger_lib.dll") };
    if marker.format != format || marker.version != "automation-v2" || marker.data != "data" || marker.mode != "portable" {
        return Err("便携清单版本或路径不匹配".into());
    }
    verify(exe_root, metadata, &marker, native_host)?;
    writable(exe_root)?;
    Ok((exe_root.join("data"), true))
}

pub fn ensure_portable_layout(data: &Path) -> Result<(), String> {
    fs::create_dir_all(data).map_err(|e| format!("无法建立便携数据目录，请将整个目录复制到可写位置。{e}"))?;
    regular(data)?;
    writable(data)?;
    let lock_path = data.join(".portable-layout.lock");
    if lock_path.try_exists().map_err(|e| e.to_string())? { regular(&lock_path)?; }
    let mut options = OpenOptions::new();
    options.read(true).write(true).create(true);
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        options.share_mode(0);
    }
    let _lock = options.open(lock_path).map_err(|e| format!("便携目录正被初始化或不可写：{e}"))?;
    let layout = data.join("portable-layout.json");
    if layout.try_exists().map_err(|e| e.to_string())? {
        regular(&layout)?;
        if fs::read(&layout).map_err(|e| e.to_string())? != LAYOUT { return Err("便携数据布局损坏或不兼容，请恢复备份".into()); }
    } else {
        write_atomic_file(&layout, LAYOUT)?;
    }
    for part in ["cache", "cache/temp", "cache/paddlex", "cache/profile", "models", "backups", "logs"] {
        let path = data.join(part);
        fs::create_dir_all(&path).map_err(|e| format!("{}: {e}", path.display()))?;
        plain_parents(&path, &mut HashSet::new())?;
        writable(&path)?;
    }
    Ok(())
}

#[cfg_attr(not(test), allow(dead_code))]
pub fn data_root(exe_root: &Path) -> Result<(PathBuf, bool), String> {
    let (data, portable) = determine_root(exe_root)?;
    if portable {
        ensure_portable_layout(&data)?;
    }
    Ok((data, portable))
}

fn write_atomic_file(target: &Path, bytes: &[u8]) -> Result<(), String> {
    let parent = target.parent().ok_or("目标路径缺少父目录")?;
    let file_name = target.file_name().and_then(|n| n.to_str()).unwrap_or("tmp");
    let tmp = parent.join(format!(".{file_name}.{}.tmp", uuid::Uuid::new_v4()));
    let mut out = File::create_new(&tmp).map_err(|e| e.to_string())?;
    out.write_all(bytes).and_then(|_| out.sync_all()).map_err(|e| e.to_string())?;
    drop(out);
    fs::rename(&tmp, target).map_err(|e| {
        let _ = fs::remove_file(&tmp);
        e.to_string()
    })
}

fn root_control_paths(data_dir: &Path) -> Result<(PathBuf, PathBuf, PathBuf, String), String> {
    let parent = data_dir.parent().ok_or("数据目录缺少可写父目录")?.to_path_buf();
    plain_parents(&parent, &mut HashSet::new())?;
    let tag = data_dir.file_name().and_then(|n| n.to_str()).filter(|s| !s.is_empty()).unwrap_or("data").to_owned();
    let pending = parent.join(format!(".{tag}.pending-migration.json"));
    let notice = parent.join(format!(".{tag}.migration-notice.json"));
    Ok((parent, pending, notice, tag))
}

struct MigrationLockGuard {
    file: Option<File>,
    path: PathBuf,
}

impl Drop for MigrationLockGuard {
    fn drop(&mut self) {
        self.file.take();
        let _ = fs::remove_file(&self.path);
    }
}

fn acquire_migration_lock(parent: &Path, tag: &str) -> Result<MigrationLockGuard, PortableError> {
    let lock_path = parent.join(format!(".{tag}.migration.lock"));
    if lock_path.try_exists().map_err(|e| PortableError::storage(e.to_string()))? {
        regular(&lock_path).map_err(PortableError::storage)?;
    }
    let mut options = OpenOptions::new();
    options.read(true).write(true).create(true);
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        options.share_mode(0);
    }
    let file = options.open(&lock_path).map_err(|e| {
        if e.raw_os_error() == Some(32) || e.kind() == std::io::ErrorKind::WouldBlock {
            PortableError::busy("当前已有数据迁移操作正在进行，请稍后重试。")
        } else {
            PortableError::storage(format!("无法获取迁移互斥锁：{e}"))
        }
    })?;
    Ok(MigrationLockGuard { file: Some(file), path: lock_path })
}

fn run_root_inspect(args: &[String]) -> Result<Value, PortableError> {
    let (python, work_dir, _) = crate::sidecar::python_runtime_paths().map_err(PortableError::storage)?;
    let script = work_dir.join("backend").join("storage").join("root_inspect.py");
    if !script.is_file() {
        return Err(PortableError::storage(format!("缺少数据检查工具：{}", script.display())));
    }
    let mut cmd = crate::sidecar::python_tool_command(&python);
    cmd.arg("-I")
        .arg("-B")
        .arg(&script)
        .args(args)
        .current_dir(&work_dir);
    let output = cmd.output().map_err(|e| PortableError::storage(format!("无法启动数据检查工具：{e}")))?;
    let parsed: PythonToolEnvelope = serde_json::from_slice(&output.stdout).map_err(|_| {
        let stderr = String::from_utf8_lossy(&output.stderr);
        if stderr.trim().is_empty() {
            PortableError::storage(format!("数据检查工具返回非预期结果 (exit={:?})", output.status.code()))
        } else {
            PortableError::storage(format!("数据检查失败：{}", stderr.trim()))
        }
    })?;
    if !parsed.ok {
        return Err(PortableError::from_tool_code(
            parsed.code.as_deref(),
            parsed.error.unwrap_or_else(|| "数据检查失败".into()),
        ));
    }
    Ok(parsed.result.unwrap_or(Value::Null))
}

fn strip_verbatim(path: PathBuf) -> PathBuf {
    #[cfg(windows)]
    {
        if let Some(s) = path.to_str() {
            if let Some(rest) = s.strip_prefix(r"\\?\") {
                if !rest.starts_with("UNC\\") {
                    return PathBuf::from(rest);
                }
            }
        }
    }
    path
}

fn validate_local_candidate(raw_path: &str) -> Result<PathBuf, PortableError> {
    let trimmed = raw_path.trim();
    if trimmed.is_empty() {
        return Err(PortableError::invalid_params("请选择旧数据目录路径。"));
    }
    let path = Path::new(trimmed);
    if !path.is_absolute()
        || trimmed.starts_with("\\\\")
        || path.components().any(|c| matches!(c, Component::ParentDir))
    {
        return Err(PortableError::invalid_params("必须选择本机非网络的绝对路径，且不能包含 .."));
    }
    #[cfg(windows)]
    local_volume(path).map_err(PortableError::invalid_params)?;
    plain_parents(path, &mut HashSet::new()).map_err(PortableError::invalid_params)?;
    let canonical = fs::canonicalize(path).map_err(|e| PortableError::invalid_params(format!("无法解析所选路径：{e}")))?;
    Ok(strip_verbatim(canonical))
}

fn normalize_comparable(path: &Path) -> PathBuf {
    strip_verbatim(fs::canonicalize(path).unwrap_or_else(|_| path.to_path_buf()))
}

fn paths_overlap(a: &Path, b: &Path) -> bool {
    let ca = normalize_comparable(a);
    let cb = normalize_comparable(b);
    ca == cb || ca.starts_with(&cb) || cb.starts_with(&ca)
}

pub fn inspect_data_root_for_ui(active_data_dir: &Path, source_path: &str) -> Result<Value, PortableError> {
    let candidate = validate_local_candidate(source_path)?;
    let overlap = paths_overlap(&candidate, active_data_dir);
    let source_info = if overlap {
        json!({ "path": candidate.to_string_lossy(), "existing": false })
    } else {
        let source_args = vec!["--inspect".into(), candidate.to_string_lossy().into_owned()];
        run_root_inspect(&source_args)?
    };

    let current_info = if active_data_dir.exists() {
        let cur_args = vec![
            "--inspect".into(),
            active_data_dir.to_string_lossy().into_owned(),
            "--allow-empty-scaffold".into(),
        ];
        run_root_inspect(&cur_args).unwrap_or_else(|e| json!({
            "path": active_data_dir.to_string_lossy(),
            "existing": true,
            "error": e.message
        }))
    } else {
        json!({
            "path": active_data_dir.to_string_lossy(),
            "existing": false,
            "targets": 0,
            "scripts": 0
        })
    };

    let (_, pending_path, _, _) = root_control_paths(active_data_dir).map_err(PortableError::storage)?;
    let pending_source = if pending_path.is_file() {
        serde_json::from_slice::<PendingMigration>(&fs::read(&pending_path).unwrap_or_default())
            .ok()
            .map(|p| p.source_path)
    } else {
        None
    };

    let existing = source_info.get("existing").and_then(Value::as_bool).unwrap_or(false);
    let blocker = if overlap {
        Some("不能选择当前正在使用的数据目录或其上下级目录。".to_string())
    } else if !existing {
        Some("所选目录未包含可迁移的 ScreenTrigger 配置、目标或脚本数据。".to_string())
    } else {
        None
    };

    Ok(json!({
        "source": source_info,
        "current": current_info,
        "can_migrate": blocker.is_none(),
        "blocker": blocker,
        "pending_source": pending_source,
    }))
}

pub fn schedule_data_migration(active_data_dir: &Path, source_path: Option<&str>) -> Result<Value, PortableError> {
    let (parent, pending_path, _, tag) = root_control_paths(active_data_dir).map_err(PortableError::storage)?;
    let _mig_lock = acquire_migration_lock(&parent, &tag)?;
    let Some(raw) = source_path else {
        if pending_path.try_exists().map_err(|e| PortableError::storage(e.to_string()))? {
            regular(&pending_path).map_err(PortableError::storage)?;
            fs::remove_file(&pending_path).map_err(|e| PortableError::storage(format!("无法取消待迁移计划：{e}")))?;
        }
        return Ok(json!({ "scheduled": false, "pending_source": Value::Null }));
    };

    let inspected = inspect_data_root_for_ui(active_data_dir, raw)?;
    if !inspected.get("can_migrate").and_then(Value::as_bool).unwrap_or(false) {
        let msg = inspected.get("blocker").and_then(Value::as_str).unwrap_or("所选目录无法迁移。");
        return Err(PortableError::invalid_params(msg));
    }
    writable(&parent).map_err(PortableError::storage)?;
    let normalized = inspected["source"]["path"].as_str().unwrap_or(raw).to_string();
    let payload = PendingMigration {
        source_path: normalized.clone(),
        scheduled_at: crate::sidecar::rfc3339_now(),
    };
    write_atomic_file(&pending_path, serde_json::to_vec(&payload).map_err(|e| PortableError::storage(e.to_string()))?.as_slice())
        .map_err(PortableError::storage)?;
    Ok(json!({
        "scheduled": true,
        "pending_source": normalized,
        "target_data_root": active_data_dir.to_string_lossy(),
        "requires_restart": true,
    }))
}

pub fn consume_migration_notice(active_data_dir: &Path, consume: bool) -> Result<Value, PortableError> {
    let (parent, pending_path, notice_path, tag) = root_control_paths(active_data_dir).map_err(PortableError::storage)?;
    let _mig_lock = acquire_migration_lock(&parent, &tag)?;
    let pending_source = if pending_path.is_file() {
        regular(&pending_path).ok().and_then(|_| {
            serde_json::from_slice::<PendingMigration>(&fs::read(&pending_path).ok()?)
                .ok()
                .map(|p| p.source_path)
        })
    } else {
        None
    };

    let notice = if notice_path.is_file() {
        let parsed = regular(&notice_path).ok().and_then(|_| {
            serde_json::from_slice::<Value>(&fs::read(&notice_path).ok()?).ok()
        });
        if consume {
            let _ = fs::remove_file(&notice_path);
        }
        parsed
    } else {
        None
    };

    Ok(json!({
        "notice": notice,
        "pending_source": pending_source,
        "current_data_root": active_data_dir.to_string_lossy(),
    }))
}

fn next_backup_path(parent: &Path, tag: &str) -> PathBuf {
    let stamp: String = crate::sidecar::rfc3339_now().chars().filter(|c| c.is_ascii_alphanumeric()).collect();
    let base = parent.join(format!("{tag}.migrated-backup-{stamp}"));
    if !base.exists() {
        return base;
    }
    for n in 1..1000 {
        let candidate = parent.join(format!("{tag}.migrated-backup-{stamp}-{n}"));
        if !candidate.exists() {
            return candidate;
        }
    }
    parent.join(format!("{tag}.migrated-backup-{}", uuid::Uuid::new_v4()))
}

/// Runs before sidecar/layout opens `target_data_dir`. Failures leave existing `target_data_dir` intact and write an error notice.
pub fn apply_pending_migration(target_data_dir: &Path, portable: bool, weights_dir: Option<&Path>) {
    let Ok((parent, pending_path, notice_path, tag)) = root_control_paths(target_data_dir) else { return; };
    let Ok(_mig_lock) = acquire_migration_lock(&parent, &tag) else { return; };
    if !pending_path.exists() {
        return;
    }

    let outcome: Result<Value, String> = (|| {
        regular(&pending_path)?;
        let pending: PendingMigration = serde_json::from_slice(&fs::read(&pending_path).map_err(|e| e.to_string())?)
            .map_err(|e| format!("待迁移配置损坏：{e}"))?;
        let candidate = validate_local_candidate(&pending.source_path).map_err(|e| e.message)?;
        if paths_overlap(&candidate, target_data_dir) {
            return Err("待迁移目录与当前数据目录路径重叠，已跳过迁移。".into());
        }
        writable(&parent)?;

        let stage_wrapper = parent.join(format!(".{tag}.migration-stage-{}", uuid::Uuid::new_v4()));
        fs::create_dir_all(&stage_wrapper).map_err(|e| format!("无法创建暂存目录：{e}"))?;
        let stage_data = stage_wrapper.join("data");
        let copy_res: Result<Value, String> = (|| {
            let mut args = vec![
                "--stage-copy".into(),
                candidate.to_string_lossy().into_owned(),
                stage_data.to_string_lossy().into_owned(),
                "--verify-target-free".into(),
                target_data_dir.to_string_lossy().into_owned(),
            ];
            if let Some(w) = weights_dir.filter(|p| p.is_dir()) {
                args.push("--weights".into());
                args.push(w.to_string_lossy().into_owned());
            }
            let verified = run_root_inspect(&args).map_err(|e| e.message)?;
            if portable {
                ensure_portable_layout(&stage_data)?;
            }
            Ok(verified)
        })();

        let verified = match copy_res {
            Ok(v) => v,
            Err(err) => {
                let _ = fs::remove_dir_all(&stage_wrapper);
                return Err(err);
            }
        };

        let mut backup_used: Option<PathBuf> = None;
        if target_data_dir.exists() {
            let backup_path = next_backup_path(&parent, &tag);
            if let Err(e) = fs::rename(target_data_dir, &backup_path) {
                let _ = fs::remove_dir_all(&stage_wrapper);
                return Err(format!("无法备份当前数据目录到 {}：{e}", backup_path.display()));
            }
            backup_used = Some(backup_path);
        }

        if let Err(e) = fs::rename(&stage_data, target_data_dir) {
            if let Some(ref backup_path) = backup_used {
                let _ = fs::rename(backup_path, target_data_dir);
            }
            let _ = fs::remove_dir_all(&stage_wrapper);
            return Err(format!("替换数据目录失败，已恢复原目录：{e}"));
        }
        let _ = fs::remove_dir_all(&stage_wrapper);

        Ok(json!({
            "success": true,
            "source": candidate.to_string_lossy(),
            "backup_path": backup_used.map(|p| p.to_string_lossy().into_owned()),
            "targets": verified.get("targets").cloned().unwrap_or(json!(0)),
            "scripts": verified.get("scripts").cloned().unwrap_or(json!(0)),
            "files_verified": verified.get("files_verified").cloned().unwrap_or(json!(0)),
            "completed_at": crate::sidecar::rfc3339_now(),
        }))
    })();

    let _ = fs::remove_file(&pending_path);
    let notice = match outcome {
        Ok(val) => val,
        Err(err) => json!({
            "success": false,
            "error": err,
            "completed_at": crate::sidecar::rfc3339_now(),
        }),
    };
    if let Ok(bytes) = serde_json::to_vec(&notice) {
        let _ = write_atomic_file(&notice_path, &bytes);
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn compact_kit_verifies_private_host_and_keeps_data_beside_the_entry() {
        let root = std::env::temp_dir().join(uuid::Uuid::new_v4().to_string());
        let metadata = root.join(COMPACT_METADATA);
        fs::create_dir_all(&metadata).unwrap();
        let mut entries = Vec::new();
        for path in ["ScreenTrigger.exe", COMPACT_HOST, "resources/python/python.exe", "resources/backend/main.py"] {
            let target = root.join(path);
            fs::create_dir_all(target.parent().unwrap()).unwrap();
            fs::write(target, b"abc").unwrap();
            entries.push(json!({"path":path,"bytes":3,"sha256":format!("{:x}",Sha256::digest(b"abc"))}));
        }
        assert!(data_root(&root).is_err());
        let raw = serde_json::to_vec(&entries).unwrap();
        fs::write(metadata.join("portable-core.json"), &raw).unwrap();
        fs::write(metadata.join(MARKER), json!({"format":2,"mode":"portable","version":"automation-v2",
            "data":"data","core_sha256":format!("{:x}",Sha256::digest(raw))}).to_string()).unwrap();
        assert_eq!(data_root(&root).unwrap(), (root.join("data"), true));
        fs::write(root.join(COMPACT_HOST), b"xyz").unwrap();
        assert!(data_root(&root).unwrap_err().contains("哈希"));
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn marker_requires_verified_core_and_data_follows_the_executable() {
        let root = std::env::temp_dir().join(uuid::Uuid::new_v4().to_string());
        fs::create_dir(&root).unwrap();
        let installed = root.join("external");
        assert!(data_root(&root).is_err());
        fs::write(root.join("data-root.txt"), installed.to_str().unwrap()).unwrap();
        assert_eq!(data_root(&root).unwrap(), (installed, false));
        let mut entries = vec![];
        for file in ["ScreenTrigger.exe", "screen_trigger_lib.dll", "resources/python/python.exe", "resources/backend/main.py"] {
            let target = root.join(file);
            fs::create_dir_all(target.parent().unwrap()).unwrap();
            fs::write(target, b"abc").unwrap();
            entries.push(json!({"path":file,"bytes":3,"sha256":format!("{:x}",Sha256::digest(b"abc"))}));
        }
        let manifest = serde_json::to_vec(&entries).unwrap();
        fs::write(root.join("portable-core.json"), &manifest).unwrap();
        fs::write(root.join(MARKER), json!({"format":1,"mode":"portable","version":"automation-v2","data":"data",
            "core_sha256":format!("{:x}",Sha256::digest(manifest))}).to_string()).unwrap();
        assert_eq!(data_root(&root).unwrap(), (root.join("data"), true));
        fs::write(root.join("resources/backend/main.py"), b"def").unwrap();
        assert!(data_root(&root).unwrap_err().contains("哈希"));
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn migration_schedule_and_cold_apply_preserves_backup_and_emits_notice() {
        let workspace = std::env::temp_dir().join(uuid::Uuid::new_v4().to_string());
        let old_root = workspace.join("old-data");
        let new_parent = workspace.join("new-kit");
        let active_data = new_parent.join("data");
        fs::create_dir_all(&old_root).unwrap();
        fs::create_dir_all(&active_data).unwrap();
        fs::write(active_data.join("marker.txt"), b"prior").unwrap();
        // Inspect rejects empty old_root
        let inspected_empty = inspect_data_root_for_ui(&active_data, old_root.to_str().unwrap()).unwrap();
        assert_eq!(inspected_empty["can_migrate"], json!(false));

        // Write valid minimal config.json into old_root
        fs::write(
            old_root.join("config.json"),
            json!({
                "schema_version": 2,
                "revision": 1,
                "general": { "language": "zh-CN", "theme": "system" },
                "recognition": {
                    "default_frequency_hz": 2.0,
                    "default_threshold": 0.85,
                    "rgb_tolerance": { "r": 15, "g": 15, "b": 15 },
                    "hsv_tolerance": { "h": 10, "s": 20, "v": 20 },
                    "ocr_model_id": null,
                    "ocr_min_confidence": 0.7,
                    "model_directory": "models"
                },
                "capture": { "preview_hz": 10, "png_compression_level": 6 },
                "input": { "allow_exit": false, "move_duration_ms": 200, "type_interval_ms": 50 },
                "execution": { "total_timeout_ms": 0 },
                "hotkeys": { "start_selection": "Ctrl+Alt+S", "stop_script": "Ctrl+Alt+X", "pause_script": "Ctrl+Alt+P" },
                "logging": { "level": "info", "rotate_bytes": 1048576, "file_count": 3 }
            }).to_string(),
        ).unwrap();

        let inspected = inspect_data_root_for_ui(&active_data, old_root.to_str().unwrap()).unwrap();
        assert_eq!(inspected["can_migrate"], json!(true));
        assert!(inspect_data_root_for_ui(&active_data, new_parent.to_str().unwrap()).unwrap()["can_migrate"] == json!(false));

        let scheduled = schedule_data_migration(&active_data, Some(old_root.to_str().unwrap())).unwrap();
        assert_eq!(scheduled["scheduled"], json!(true));

        apply_pending_migration(&active_data, true, None);

        assert!(active_data.join("config.json").is_file());
        assert!(active_data.join("portable-layout.json").is_file());
        let notice = consume_migration_notice(&active_data, true).unwrap();
        assert_eq!(notice["notice"]["success"], json!(true));
        let backup_path = PathBuf::from(notice["notice"]["backup_path"].as_str().unwrap());
        assert!(backup_path.join("marker.txt").is_file());
        assert!(consume_migration_notice(&active_data, false).unwrap()["notice"].is_null());

        fs::remove_dir_all(workspace).unwrap();
    }

    #[test]
    fn corrupt_source_returns_data_corrupt_and_migration_lock_returns_busy() {
        let workspace = std::env::temp_dir().join(uuid::Uuid::new_v4().to_string());
        let old_root = workspace.join("old-data");
        let new_parent = workspace.join("new-kit");
        let active_data = new_parent.join("data");
        fs::create_dir_all(&old_root).unwrap();
        fs::create_dir_all(&active_data).unwrap();
        fs::write(old_root.join("config.json"), b"{broken").unwrap();

        let err = inspect_data_root_for_ui(&active_data, old_root.to_str().unwrap()).unwrap_err();
        assert_eq!(err.code, "DATA_CORRUPT");

        {
            let _held = acquire_migration_lock(&new_parent, "data").unwrap();
            let sched_err = schedule_data_migration(&active_data, None).unwrap_err();
            assert_eq!(sched_err.code, "BUSY");
            let notice_err = consume_migration_notice(&active_data, false).unwrap_err();
            assert_eq!(notice_err.code, "BUSY");

            let pending_file = new_parent.join(".data.pending-migration.json");
            fs::write(&pending_file, b"{}").unwrap();
            apply_pending_migration(&active_data, false, None);
            assert!(pending_file.exists(), "busy lock must leave pending file untouched");
        }

        fs::remove_dir_all(workspace).unwrap();
    }
}
