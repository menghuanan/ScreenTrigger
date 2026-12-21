//! Release data-root selection, portable integrity verification, and controlled cold migration.
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use sha2::{Digest, Sha256};
use std::collections::HashSet;
use std::fs::{self, File, OpenOptions};
use std::io::{Read, Write};
use std::path::{Component, Path, PathBuf};

const LOCK_FILES: &[&str] = &["engine-session.lock", "writer.lock", ".portable-layout.lock"];
const MIGRATION_RECOVERY_PREFIX: &str = "[MIGRATION_RECOVERY_REQUIRED]";

#[cfg_attr(not(test), allow(dead_code))]
pub const MARKER: &str = "ScreenTrigger.portable.json";
const COMPACT_METADATA: &str = "resources/manifest";
const COMPACT_HOST: &str = "resources/ui/screen_trigger_lib.dll";
const LAYOUT: &[u8] = b"{\"format\":1,\"data\":\"data\"}";

#[derive(Deserialize)]
struct Marker { format: u32, version: String, mode: String, data: String, core_sha256: String }

#[derive(Deserialize)]
struct Entry { path: String, bytes: u64, sha256: String }

#[derive(Serialize, Deserialize, Clone, Debug)]
struct PendingMigration {
    source_path: String,
    scheduled_at: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    migration_id: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    target_data_dir: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    backup_path: Option<String>,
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

fn plain_existing_ancestors(path: &Path, checked: &mut HashSet<PathBuf>) -> Result<(), String> {
    let mut probe = Some(path);
    while let Some(cur) = probe {
        if cur.try_exists().map_err(|e| e.to_string())? {
            return plain_parents(cur, checked);
        }
        probe = cur.parent();
    }
    Ok(())
}

fn normalize_target_path(path: &Path) -> Result<PathBuf, String> {
    if path.exists() {
        regular(path)?;
        plain_parents(path, &mut HashSet::new())?;
        return Ok(strip_verbatim(fs::canonicalize(path).map_err(|e| e.to_string())?));
    }
    let parent = path.parent().ok_or_else(|| format!("数据目录缺少父目录：{}", path.display()))?;
    let name = path.file_name().ok_or_else(|| format!("数据目录缺少目录名：{}", path.display()))?;
    plain_parents(parent, &mut HashSet::new())?;
    let canon_parent = strip_verbatim(fs::canonicalize(parent).map_err(|e| e.to_string())?);
    Ok(canon_parent.join(name))
}

fn same_local_path(a: &Path, b: &Path) -> bool {
    #[cfg(windows)]
    {
        a.to_string_lossy().eq_ignore_ascii_case(&b.to_string_lossy())
    }
    #[cfg(not(windows))]
    {
        a == b
    }
}

fn check_pending_target(pending: &PendingMigration, current: &Path) -> Result<(), String> {
    let recorded = pending.target_data_dir.as_deref().map(Path::new)
        .ok_or("旧迁移预约未记录目标目录，已拒绝执行。请在当前目录重新预约。")?;
    if !recorded.is_absolute() || recorded.components().any(|c| matches!(c, Component::ParentDir)) {
        return Err("迁移预约中的目标路径无效，请在当前目录重新预约。".into());
    }
    // The scheduler saves a canonical path. Do not probe a different kit's recorded location.
    let recorded = strip_verbatim(recorded.to_path_buf());
    if !same_local_path(&recorded, current) {
        return Err(format!(
            "预约目标目录（{}）与当前数据目录（{}）不匹配，已跳过迁移。请在当前目录重新预约。",
            recorded.display(), current.display()
        ));
    }
    Ok(())
}

fn root_control_paths(data_dir: &Path) -> Result<(PathBuf, PathBuf, PathBuf, String), String> {
    let parent = data_dir.parent().ok_or("数据目录缺少可写父目录")?.to_path_buf();
    plain_existing_ancestors(&parent, &mut HashSet::new())?;
    let tag = data_dir.file_name().and_then(|n| n.to_str()).filter(|s| !s.is_empty()).unwrap_or("data").to_owned();
    let pending = parent.join(format!(".{tag}.pending-migration.json"));
    let notice = parent.join(format!(".{tag}.migration-notice.json"));
    Ok((parent, pending, notice, tag))
}

fn recovery_control_path(parent: &Path, tag: &str) -> PathBuf {
    parent.join(format!(".{tag}.migration-recovery.json"))
}

#[derive(Serialize, Deserialize, Clone, Debug, PartialEq, Eq)]
struct SnapshotFileEntry {
    path: String,
    bytes: u64,
    sha256: String,
}

#[derive(Serialize, Deserialize, Clone, Debug, PartialEq, Eq)]
struct DirSnapshot {
    dirs: Vec<String>,
    files: Vec<SnapshotFileEntry>,
    total_bytes: u64,
}

#[derive(Serialize, Deserialize, Clone, Debug)]
struct SwapOutcomeRecord {
    ok: bool,
    error: Option<String>,
}

#[derive(Serialize, Deserialize, Clone, Debug)]
struct RollbackOutcomeRecord {
    attempted: bool,
    ok: bool,
    verified: bool,
    error: Option<String>,
}

// Keep the v2 snapshot layout readable by older hosts. New records also carry the
// counts from the verified copy, so interrupted cleanup needs no second scan.
#[derive(Serialize, Deserialize, Clone, Debug)]
struct VerifiedSwapInventory {
    #[serde(flatten)]
    snapshot: DirSnapshot,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    targets: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    scripts: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    files_verified: Option<u64>,
}

impl VerifiedSwapInventory {
    fn success_notice(&self, source: Option<&str>, backup: Option<&str>) -> Value {
        let mut notice = json!({
            "success": true,
            "source": source,
            "backup_path": backup,
            "files_verified": self.files_verified.unwrap_or(self.snapshot.files.len() as u64),
            "completed_at": crate::sidecar::rfc3339_now(),
        });
        if let Some(count) = self.targets {
            notice["targets"] = json!(count);
        }
        if let Some(count) = self.scripts {
            notice["scripts"] = json!(count);
        }
        notice
    }
}

#[derive(Serialize, Deserialize, Clone, Debug)]
struct MigrationRecoveryRecord {
    version: u32,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    migration_id: Option<String>,
    state: String,
    target_data_dir: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    target_parent_dir: Option<String>,
    backup_path: Option<String>,
    source_path: Option<String>,
    swap_result: SwapOutcomeRecord,
    rollback_result: RollbackOutcomeRecord,
    pre_migration_inventory: Option<DirSnapshot>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    post_swap_inventory: Option<VerifiedSwapInventory>,
    created_at: String,
}

fn capture_dir_snapshot(root: &Path) -> Result<DirSnapshot, String> {
    regular(root)?;
    let mut dirs = Vec::new();
    let mut files = Vec::new();
    let mut total_bytes: u64 = 0;

    fn walk(
        base: &Path,
        cur: &Path,
        dirs: &mut Vec<String>,
        files: &mut Vec<SnapshotFileEntry>,
        total_bytes: &mut u64,
    ) -> Result<(), String> {
        let mut entries: Vec<fs::DirEntry> = fs::read_dir(cur)
            .map_err(|e| format!("无法遍历目录 {}：{e}", cur.display()))?
            .collect::<Result<Vec<_>, _>>()
            .map_err(|e| format!("读取目录项失败 {}：{e}", cur.display()))?;
        entries.sort_by_key(|e| e.file_name());
        for entry in entries {
            let path = entry.path();
            let name = entry.file_name();
            let name_str = name.to_string_lossy();
            let meta = fs::symlink_metadata(&path).map_err(|e| format!("无法读取 {} 元数据：{e}", path.display()))?;
            if meta.file_type().is_symlink() {
                return Err(format!("数据目录包含不支持的符号链接：{}", path.display()));
            }
            let rel = path
                .strip_prefix(base)
                .map_err(|e| e.to_string())?
                .components()
                .map(|c| c.as_os_str().to_string_lossy().into_owned())
                .collect::<Vec<_>>()
                .join("/");
            if meta.is_dir() {
                dirs.push(rel);
                walk(base, &path, dirs, files, total_bytes)?;
            } else if meta.is_file() {
                if LOCK_FILES.contains(&name_str.as_ref()) {
                    continue;
                }
                let mut f = File::open(&path).map_err(|e| format!("无法读取文件 {}：{e}", path.display()))?;
                let mut hasher = Sha256::new();
                let mut buf = [0u8; 65536];
                let mut size: u64 = 0;
                loop {
                    let n = f.read(&mut buf).map_err(|e| format!("读取文件失败 {}：{e}", path.display()))?;
                    if n == 0 {
                        break;
                    }
                    hasher.update(&buf[..n]);
                    size += n as u64;
                }
                *total_bytes += size;
                files.push(SnapshotFileEntry {
                    path: rel,
                    bytes: size,
                    sha256: format!("{:x}", hasher.finalize()),
                });
            }
        }
        Ok(())
    }

    walk(root, root, &mut dirs, &mut files, &mut total_bytes)?;
    dirs.sort();
    files.sort_by(|a, b| a.path.cmp(&b.path));
    Ok(DirSnapshot { dirs, files, total_bytes })
}

fn verify_dir_snapshot(root: &Path, expected: &DirSnapshot) -> Result<(), String> {
    if !root.exists() {
        return Err(format!("目标数据目录不存在：{}", root.display()));
    }
    if !root.is_dir() {
        return Err(format!("目标路径不是目录：{}", root.display()));
    }
    let actual = capture_dir_snapshot(root)?;
    if actual.dirs != expected.dirs {
        return Err(format!(
            "恢复后目录结构不一致（期望 {} 个子目录，实际 {} 个）",
            expected.dirs.len(),
            actual.dirs.len()
        ));
    }
    if actual.files.len() != expected.files.len() {
        return Err(format!(
            "恢复后文件数量不一致（期望 {} 个，实际 {} 个）",
            expected.files.len(),
            actual.files.len()
        ));
    }
    for (exp, act) in expected.files.iter().zip(actual.files.iter()) {
        if exp != act {
            return Err(format!(
                "恢复后文件校验不一致：期望 {} ({}B, {})，实际 {} ({}B, {})",
                exp.path, exp.bytes, exp.sha256, act.path, act.bytes, act.sha256
            ));
        }
    }
    Ok(())
}

fn ensure_target_unlocked(target_data_dir: &Path) -> Result<(), String> {
    if !target_data_dir.exists() {
        return Ok(());
    }
    regular(target_data_dir)?;
    let layout_lock = target_data_dir.join(".portable-layout.lock");
    if layout_lock.try_exists().map_err(|e| e.to_string())? {
        regular(&layout_lock)?;
        let mut options = OpenOptions::new();
        options.read(true).write(true);
        #[cfg(windows)]
        {
            use std::os::windows::fs::OpenOptionsExt;
            options.share_mode(0);
        }
        options
            .open(&layout_lock)
            .map_err(|e| format!("目标数据目录正在被另一实例锁定（.portable-layout.lock）：{e}"))?;
    }
    let catalog_dir = target_data_dir.join("catalog");
    if catalog_dir.is_dir() {
        let writer_lock = catalog_dir.join("writer.lock");
        if writer_lock.try_exists().map_err(|e| e.to_string())? {
            return Err("目标数据目录仍有正在写入的事务（writer.lock），请先停止其他实例。".into());
        }
        let session_lock = catalog_dir.join("engine-session.lock");
        if session_lock.try_exists().map_err(|e| e.to_string())? {
            #[cfg(windows)]
            {
                use std::os::windows::io::AsRawHandle;
                use windows::Win32::Foundation::HANDLE;
                use windows::Win32::Storage::FileSystem::{
                    LockFileEx, UnlockFileEx, LOCKFILE_EXCLUSIVE_LOCK, LOCKFILE_FAIL_IMMEDIATELY,
                };
                use windows::Win32::System::IO::OVERLAPPED;

                let file = OpenOptions::new()
                    .read(true)
                    .write(true)
                    .open(&session_lock)
                    .map_err(|e| format!("无法检查目标数据目录会话锁：{e}"))?;
                let mut overlapped = OVERLAPPED::default();
                let res = unsafe {
                    LockFileEx(
                        HANDLE(file.as_raw_handle()),
                        LOCKFILE_EXCLUSIVE_LOCK | LOCKFILE_FAIL_IMMEDIATELY,
                        Some(0),
                        1,
                        0,
                        &mut overlapped,
                    )
                };
                if res.is_err() {
                    return Err("目标数据目录仍有运行中的引擎实例（engine-session.lock），请先关闭后再试。".into());
                }
                let _ = unsafe { UnlockFileEx(HANDLE(file.as_raw_handle()), Some(0), 1, 0, &mut overlapped) };
            }
        }
    }
    Ok(())
}

fn describe_recovery_block(recovery_path: &Path, target_data_dir: &Path) -> String {
    let parsed = regular(recovery_path)
        .ok()
        .and_then(|_| fs::read(recovery_path).ok())
        .and_then(|bytes| serde_json::from_slice::<MigrationRecoveryRecord>(&bytes).ok());
    let Some(rec) = parsed else {
        return format!(
            "{MIGRATION_RECOVERY_PREFIX} 检测到未完成的迁移恢复状态文件 {}，但无法解析。为防止新建空库覆盖原数据，已阻止本次启动；请手动检查并恢复目录 {} 后再确认继续。",
            recovery_path.display(),
            target_data_dir.display()
        );
    };
    let target_matches = normalize_target_path(target_data_dir)
        .and_then(|cur| normalize_target_path(Path::new(&rec.target_data_dir)).map(|expected| same_local_path(&cur, &expected)))
        .unwrap_or(false);
    let mismatch_note = if target_matches {
        ""
    } else {
        "\n警告：该恢复记录的目标路径与当前数据目录不匹配（可能是误复制自其他目录的恢复记录），自动恢复已禁止移动任何目录。"
    };
    let backup_desc = match rec.backup_path.as_deref() {
        Some(bp) => {
            let p = Path::new(bp);
            let exists_note = if p.is_dir() {
                match rec.pre_migration_inventory.as_ref() {
                    Some(inv) => match verify_dir_snapshot(p, inv) {
                        Ok(()) => "存在且迁移前校验完整",
                        Err(_) => "存在（与迁移前基准不完全一致）",
                    },
                    None => "存在（警告：恢复记录缺少迁移前清单，无法自动校验）",
                }
            } else {
                match rec.pre_migration_inventory.as_ref() {
                    Some(_) => "不存在",
                    None => "不存在（且恢复记录缺少迁移前清单）",
                }
            };
            format!("{}（{}）", bp, exists_note)
        }
        None => "无（迁移前目标目录不存在）".into(),
    };
    if rec.state == "swap_verified" && rec.swap_result.ok {
        return format!(
            "{MIGRATION_RECOVERY_PREFIX} 新数据目录已切入并校验通过，但迁移收尾清理控制文件时中断或失败，已阻止启动以待确认恢复。\n状态：{}\n目标目录：{}\n原数据备份位置：{}\n恢复状态文件：{}",
            rec.state,
            rec.target_data_dir,
            backup_desc,
            recovery_path.display()
        );
    }
    let missing_inventory_note = if rec.backup_path.is_some() && rec.pre_migration_inventory.is_none() {
        "\n警告：恢复记录缺少迁移前原库清单，自动确认恢复已禁止放行；请按下方备份位置核对并手工恢复后再处理。"
    } else {
        ""
    };
    let swap_err = rec.swap_result.error.as_deref().unwrap_or("未知错误");
    let rb_detail = if rec.rollback_result.attempted {
        if rec.rollback_result.ok {
            format!(
                "回滚重命名返回成功但状态校验未通过：{}",
                rec.rollback_result.error.as_deref().unwrap_or("校验不一致")
            )
        } else {
            format!(
                "回滚失败：{}",
                rec.rollback_result.error.as_deref().unwrap_or("未知错误")
            )
        }
    } else {
        "未执行回滚".into()
    };
    format!(
        "{MIGRATION_RECOVERY_PREFIX} 上次冷迁移替换失败且未能确认安全回滚，已阻止启动以防止创建空数据目录。{mismatch_note}{missing_inventory_note}\n状态：{}\n替换失败原因：{}\n回滚结果：{}\n目标目录：{}\n原数据备份位置：{}\n恢复状态文件：{}",
        rec.state,
        swap_err,
        rb_detail,
        rec.target_data_dir,
        backup_desc,
        recovery_path.display()
    )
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
    let Some(raw) = source_path else {
        if !parent.exists() {
            return Ok(json!({ "scheduled": false, "pending_source": Value::Null }));
        }
        let _mig_lock = acquire_migration_lock(&parent, &tag)?;
        remove_control_file_checked(&mut |p| fs::remove_file(p).map_err(|e| e.to_string()), &pending_path, "待迁移计划")
            .map_err(|e| PortableError::storage(format!("无法取消待迁移计划：{e}")))?;
        return Ok(json!({ "scheduled": false, "pending_source": Value::Null }));
    };

    let inspected = inspect_data_root_for_ui(active_data_dir, raw)?;
    if !inspected.get("can_migrate").and_then(Value::as_bool).unwrap_or(false) {
        let msg = inspected.get("blocker").and_then(Value::as_str).unwrap_or("所选目录无法迁移。");
        return Err(PortableError::invalid_params(msg));
    }
    if !parent.exists() {
        #[cfg(windows)]
        local_volume(&parent).map_err(PortableError::storage)?;
        fs::create_dir_all(&parent).map_err(|e| PortableError::storage(format!("无法创建父目录：{e}")))?;
    }
    plain_parents(&parent, &mut HashSet::new()).map_err(PortableError::storage)?;
    let _mig_lock = acquire_migration_lock(&parent, &tag)?;
    writable(&parent).map_err(PortableError::storage)?;
    let normalized = inspected["source"]["path"].as_str().unwrap_or(raw).to_string();
    let target = normalize_target_path(active_data_dir).map_err(PortableError::storage)?;
    let payload = PendingMigration {
        source_path: normalized.clone(),
        scheduled_at: crate::sidecar::rfc3339_now(),
        migration_id: None,
        target_data_dir: Some(target.to_string_lossy().into_owned()),
        backup_path: None,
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
    if !parent.exists() {
        return Ok(json!({
            "notice": Value::Null,
            "pending_source": Value::Null,
            "current_data_root": active_data_dir.to_string_lossy(),
        }));
    }
    plain_parents(&parent, &mut HashSet::new()).map_err(PortableError::storage)?;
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

trait StageSwapOps {
    fn stage_copy(
        &self,
        source: &Path,
        stage_data: &Path,
        target_data_dir: &Path,
        portable: bool,
        weights_dir: Option<&Path>,
    ) -> Result<Value, String>;
    fn rename_dir(&self, from: &Path, to: &Path) -> Result<(), String>;
    fn write_recovery_record(&self, path: &Path, record: &MigrationRecoveryRecord) -> Result<(), String> {
        persist_recovery_record(path, record)
    }
    fn remove_file(&self, path: &Path) -> Result<(), String> {
        fs::remove_file(path).map_err(|e| e.to_string())
    }
}

struct RealStageSwapOps;

impl StageSwapOps for RealStageSwapOps {
    fn stage_copy(
        &self,
        source: &Path,
        stage_data: &Path,
        target_data_dir: &Path,
        portable: bool,
        weights_dir: Option<&Path>,
    ) -> Result<Value, String> {
        let mut args = vec![
            "--stage-copy".into(),
            source.to_string_lossy().into_owned(),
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
            ensure_portable_layout(stage_data)?;
        }
        Ok(verified)
    }

    fn rename_dir(&self, from: &Path, to: &Path) -> Result<(), String> {
        fs::rename(from, to).map_err(|e| e.to_string())
    }
}

// Deletion can succeed even with the read-only bit set. Treat it as an explicit protection.
fn can_remove_control_file(path: &Path, label: &str) -> Result<bool, String> {
    if !path.try_exists().map_err(|e| format!("无法检查{label}状态（{}）：{e}", path.display()))? {
        return Ok(false);
    }
    let meta = regular(path).map_err(|e| format!("{label}路径异常（{}）：{e}", path.display()))?;
    if !meta.is_file() || meta.permissions().readonly() {
        return Err(format!("无法移除{label}（{}）：只读或非常规文件", path.display()));
    }
    Ok(true)
}

fn remove_control_file_checked(
    remove: &mut dyn FnMut(&Path) -> Result<(), String>,
    path: &Path,
    label: &str,
) -> Result<(), String> {
    if can_remove_control_file(path, label)? {
        remove(path).map_err(|e| format!("无法移除{label}（{}）：{e}", path.display()))?;
        if path
            .try_exists()
            .map_err(|e| format!("移除后无法复核{label}状态（{}）：{e}", path.display()))?
        {
            return Err(format!("移除{label}后文件仍存在：{}", path.display()));
        }
    }
    Ok(())
}

fn clear_migration_control_files(
    ops: &dyn StageSwapOps,
    pending_path: &Path,
    recovery_path: &Path,
    context: &str,
) -> Result<(), String> {
    remove_control_file_checked(&mut |p| ops.remove_file(p), pending_path, "待迁移计划").map_err(|rm_err| {
        format!(
            "{MIGRATION_RECOVERY_PREFIX} {context}，但清理迁移控制文件失败（已保留恢复保护）：{rm_err}\n恢复状态文件：{}",
            recovery_path.display()
        )
    })?;
    remove_control_file_checked(&mut |p| ops.remove_file(p), recovery_path, "恢复保护文件").map_err(|rm_err| {
        format!(
            "{MIGRATION_RECOVERY_PREFIX} {context}，但移除恢复保护文件失败：{rm_err}\n恢复状态文件：{}",
            recovery_path.display()
        )
    })?;
    Ok(())
}

fn persist_recovery_record(recovery_path: &Path, record: &MigrationRecoveryRecord) -> Result<(), String> {
    let bytes = serde_json::to_vec_pretty(record).map_err(|e| e.to_string())?;
    write_atomic_file(recovery_path, &bytes)
}

fn acquire_startup_migration_lock(
    parent: &Path,
    tag: &str,
    pending_path: &Path,
    recovery_path: &Path,
) -> Result<Option<MigrationLockGuard>, String> {
    if !parent.exists() {
        return Ok(None);
    }
    regular(parent)?;
    let lock_path = parent.join(format!(".{tag}.migration.lock"));
    let pending_exists = pending_path.try_exists().unwrap_or(true);
    let recovery_exists = recovery_path.try_exists().unwrap_or(true);
    let lock_exists = lock_path.try_exists().unwrap_or(true);
    match acquire_migration_lock(parent, tag) {
        Ok(guard) => Ok(Some(guard)),
        Err(err) => {
            if err.code == "BUSY" || pending_exists || recovery_exists || lock_exists {
                Err(err.message)
            } else {
                Ok(None)
            }
        }
    }
}

/// Runs before sidecar/layout opens `target_data_dir`.
/// Enforces an exclusive lock on the target root, persists a pre-move recovery journal before moving original data,
/// verifies swap and rollback integrity, and blocks startup whenever the lock is held or recovery is pending.
pub fn apply_pending_migration(target_data_dir: &Path, portable: bool, weights_dir: Option<&Path>) -> Result<(), String> {
    apply_pending_migration_with(target_data_dir, portable, weights_dir, &RealStageSwapOps)
}

fn format_recovery_error_with_persist(
    recovery_path: &Path,
    target_data_dir: &Path,
    persist_res: Result<(), String>,
) -> String {
    let base_msg = describe_recovery_block(recovery_path, target_data_dir);
    match persist_res {
        Ok(()) => base_msg,
        Err(persist_err) => format!(
            "{base_msg}\n附加错误：写入/更新恢复状态文件失败（{persist_err}），已保留迁移前恢复保护记录并继续阻止启动。"
        ),
    }
}

fn apply_pending_migration_with(
    target_data_dir: &Path,
    portable: bool,
    weights_dir: Option<&Path>,
    ops: &dyn StageSwapOps,
) -> Result<(), String> {
    let (parent, pending_path, notice_path, tag) = root_control_paths(target_data_dir)?;
    let recovery_path = recovery_control_path(&parent, &tag);
    let _mig_lock = acquire_startup_migration_lock(&parent, &tag, &pending_path, &recovery_path)?;

    if recovery_path.try_exists().unwrap_or(true) {
        return Err(describe_recovery_block(&recovery_path, target_data_dir));
    }
    if !pending_path.try_exists().map_err(|e| format!("无法检查待迁移计划：{e}"))? {
        return Ok(());
    }

    // A scheduled plan has no ID. Claim it before inspecting the source so an interrupted
    // preflight or a failed deletion cannot cause another automatic migration on restart.
    let reject_plan = |reason: String| -> Result<(), String> {
        remove_control_file_checked(&mut |p| ops.remove_file(p), &pending_path, "待迁移计划")
            .map_err(|e| format!("迁移未执行：{reason}\n清理预约失败：{e}。请解除占用或修复目录权限后重启。"))?;
        let notice = json!({
            "success": false,
            "rolled_back": false,
            "retained_original": true,
            "error": reason,
            "completed_at": crate::sidecar::rfc3339_now(),
        });
        write_atomic_file(&notice_path, &serde_json::to_vec(&notice).map_err(|e| e.to_string())?)
            .map_err(|e| format!("迁移未执行：{reason}\n预约已取消，但写入迁移通知失败：{e}"))
    };

    let canon_target = normalize_target_path(target_data_dir)?;
    regular(&pending_path)?;
    let bytes = fs::read(&pending_path).map_err(|e| format!("无法读取待迁移计划（{}）：{e}", pending_path.display()))?;
    let mut pending: PendingMigration = match serde_json::from_slice(&bytes) {
        Ok(plan) => plan,
        Err(e) => return reject_plan(format!("待迁移配置损坏：{e}")),
    };
    if let Err(reason) = check_pending_target(&pending, &canon_target) {
        return reject_plan(reason);
    }
    if let Some(backup) = pending.backup_path.as_deref() {
        // A missing journal must never turn a displaced root into a fresh empty library.
        if !target_data_dir.try_exists().map_err(|e| format!("无法检查迁移目标目录：{e}"))? {
            return Err(format!(
                "迁移预约已有备份记录，但目标目录和恢复记录均不存在。已保留预约并阻止启动，请先核对备份。\n目标目录：{}\n预约中的备份路径：{}\n预约文件：{}",
                target_data_dir.display(), backup, pending_path.display()
            ));
        }
    }
    if pending.migration_id.is_some() || pending.backup_path.is_some() {
        return reject_plan("上次迁移预约已经受理，未重复执行。如仍需迁移，请重新预约。".into());
    }
    let migration_id = uuid::Uuid::new_v4().to_string();
    pending.migration_id = Some(migration_id.clone());
    write_atomic_file(&pending_path, &serde_json::to_vec(&pending).map_err(|e| e.to_string())?)
        .map_err(|e| format!("无法标记预约为已受理，尚未开始迁移（{}）：{e}", pending_path.display()))?;

    let preflight: Result<(PathBuf, Value, PathBuf, DirSnapshot), String> = (|| {
        let candidate = validate_local_candidate(&pending.source_path).map_err(|e| e.message)?;
        if paths_overlap(&candidate, target_data_dir) {
            return Err("待迁移目录与当前数据目录路径重叠，已跳过迁移。".into());
        }
        writable(&parent)?;
        ensure_target_unlocked(target_data_dir)?;

        // Keep headroom for scripts/<uuid>/<sha256>.lua in the Python copy worker.
        // The wrapper stays on the target volume and must be exclusively ours to clean up.
        let stage_wrapper = parent.join(format!(".{tag}.stage-{}", uuid::Uuid::new_v4().simple()));
        fs::create_dir(&stage_wrapper).map_err(|e| format!("无法创建暂存目录：{e}"))?;
        let stage_data = stage_wrapper.join("data");
        match ops.stage_copy(&candidate, &stage_data, target_data_dir, portable, weights_dir) {
            Ok(verified) => {
                let stage_snapshot = match capture_dir_snapshot(&stage_data) {
                    Ok(snap) => snap,
                    Err(err) => {
                        let _ = fs::remove_dir_all(&stage_wrapper);
                        return Err(err);
                    }
                };
                Ok((candidate, verified, stage_wrapper, stage_snapshot))
            }
            Err(err) => {
                let _ = fs::remove_dir_all(&stage_wrapper);
                Err(err)
            }
        }
    })();

    let (candidate, verified, stage_wrapper, stage_snapshot) = match preflight {
        Ok(val) => val,
        Err(err) => return reject_plan(err),
    };
    let stage_data = stage_wrapper.join("data");

    // Staging may take a long time. Recheck the target before taking the backup snapshot.
    let target_ready = normalize_target_path(target_data_dir)
        .and_then(|current| check_pending_target(&pending, &current))
        .and_then(|_| ensure_target_unlocked(target_data_dir));
    if let Err(err) = target_ready {
        let _ = fs::remove_dir_all(&stage_wrapper);
        return reject_plan(err);
    }

    let baseline = match target_data_dir.try_exists() {
        Ok(true) => match capture_dir_snapshot(target_data_dir) {
            Ok(snap) => Some(snap),
            Err(err) => {
                let _ = fs::remove_dir_all(&stage_wrapper);
                return reject_plan(format!("迁移前读取当前数据目录校验基线失败：{err}"));
            }
        },
        Ok(false) => None,
        Err(err) => {
            let _ = fs::remove_dir_all(&stage_wrapper);
            return reject_plan(format!("无法检查当前数据目录：{err}"));
        }
    };

    let canon_parent = normalize_comparable(&parent);
    let planned_backup = baseline.as_ref().map(|_| next_backup_path(&parent, &tag));
    pending.backup_path = planned_backup.as_ref().map(|p| p.to_string_lossy().into_owned());
    if let Err(err) = serde_json::to_vec(&pending)
        .map_err(|e| e.to_string())
        .and_then(|bytes| write_atomic_file(&pending_path, &bytes))
    {
        let _ = fs::remove_dir_all(&stage_wrapper);
        return reject_plan(format!("无法绑定本次迁移计划（原目录未移动）：{err}"));
    }

    // Persist durable recovery protection BEFORE renaming original data or swapping in staging.
    let in_progress_rec = MigrationRecoveryRecord {
        version: 2,
        migration_id: Some(migration_id.clone()),
        state: "migration_in_progress".into(),
        target_data_dir: canon_target.to_string_lossy().into_owned(),
        target_parent_dir: Some(canon_parent.to_string_lossy().into_owned()),
        backup_path: planned_backup.as_ref().map(|p| p.to_string_lossy().into_owned()),
        source_path: Some(candidate.to_string_lossy().into_owned()),
        swap_result: SwapOutcomeRecord {
            ok: false,
            error: Some("冷迁移尚未完成或进程在切换期间中断".into()),
        },
        rollback_result: RollbackOutcomeRecord {
            attempted: false,
            ok: false,
            verified: false,
            error: None,
        },
        pre_migration_inventory: baseline.clone(),
        post_swap_inventory: None,
        created_at: crate::sidecar::rfc3339_now(),
    };
    if let Err(err) = ops.write_recovery_record(&recovery_path, &in_progress_rec) {
        let _ = fs::remove_dir_all(&stage_wrapper);
        return Err(format!("无法写入迁移前恢复保护记录（原目录未移动，预约已停止自动执行）：{err}"));
    }

    let mut backup_info: Option<(PathBuf, DirSnapshot)> = None;
    if let (Some(base), Some(backup_path)) = (baseline, planned_backup) {
        if let Err(e) = ops.rename_dir(target_data_dir, &backup_path) {
            let _ = fs::remove_dir_all(&stage_wrapper);
            let backup_absent = !backup_path.try_exists().unwrap_or(true);
            let target_intact = backup_absent && verify_dir_snapshot(target_data_dir, &base).is_ok();
            if target_intact {
                clear_migration_control_files(ops, &pending_path, &recovery_path, "备份未执行且原目录完整")?;
                let err_msg = format!("无法备份当前数据目录到 {}：{e}", backup_path.display());
                let notice = json!({
                    "success": false,
                    "rolled_back": false,
                    "retained_original": true,
                    "verified_original": true,
                    "error": err_msg,
                    "completed_at": crate::sidecar::rfc3339_now(),
                });
                if let Ok(bytes) = serde_json::to_vec(&notice) {
                    let _ = write_atomic_file(&notice_path, &bytes);
                }
                return Ok(());
            }
            let rec = MigrationRecoveryRecord {
                version: 2,
                migration_id: Some(migration_id.clone()),
                state: "backup_failed_uncertain_state".into(),
                target_data_dir: canon_target.to_string_lossy().into_owned(),
                target_parent_dir: Some(canon_parent.to_string_lossy().into_owned()),
                backup_path: backup_path.exists().then(|| backup_path.to_string_lossy().into_owned()),
                source_path: Some(candidate.to_string_lossy().into_owned()),
                swap_result: SwapOutcomeRecord { ok: false, error: Some(format!("备份重命名失败：{e}")) },
                rollback_result: RollbackOutcomeRecord { attempted: false, ok: false, verified: false, error: None },
                pre_migration_inventory: Some(base),
                post_swap_inventory: None,
                created_at: crate::sidecar::rfc3339_now(),
            };
            let persist_res = ops.write_recovery_record(&recovery_path, &rec);
            return Err(format_recovery_error_with_persist(&recovery_path, target_data_dir, persist_res));
        }
        backup_info = Some((backup_path, base));
    }

    match ops.rename_dir(&stage_data, target_data_dir) {
        Ok(()) => {
            if let Err(verify_err) = verify_dir_snapshot(target_data_dir, &stage_snapshot) {
                let _ = fs::remove_dir_all(&stage_wrapper);
                let (bp_str, base_opt) = match backup_info {
                    Some((bp, base)) => (Some(bp.to_string_lossy().into_owned()), Some(base)),
                    None => (None, None),
                };
                let rec = MigrationRecoveryRecord {
                    version: 2,
                    migration_id: Some(migration_id.clone()),
                    state: "post_swap_verification_failed".into(),
                    target_data_dir: canon_target.to_string_lossy().into_owned(),
                    target_parent_dir: Some(canon_parent.to_string_lossy().into_owned()),
                    backup_path: bp_str,
                    source_path: Some(candidate.to_string_lossy().into_owned()),
                    swap_result: SwapOutcomeRecord { ok: false, error: Some(format!("新目录切入后校验未通过：{verify_err}")) },
                    rollback_result: RollbackOutcomeRecord { attempted: false, ok: false, verified: false, error: None },
                    pre_migration_inventory: base_opt,
                    post_swap_inventory: None,
                    created_at: crate::sidecar::rfc3339_now(),
                };
                let persist_res = ops.write_recovery_record(&recovery_path, &rec);
                return Err(format_recovery_error_with_persist(&recovery_path, target_data_dir, persist_res));
            }
            let _ = fs::remove_dir_all(&stage_wrapper);
            let (bp_str, base_opt) = match backup_info.as_ref() {
                Some((bp, base)) => (Some(bp.to_string_lossy().into_owned()), Some(base.clone())),
                None => (None, None),
            };
            let post = VerifiedSwapInventory {
                snapshot: stage_snapshot,
                targets: verified.get("targets").and_then(Value::as_u64),
                scripts: verified.get("scripts").and_then(Value::as_u64),
                files_verified: verified.get("files_verified").and_then(Value::as_u64),
            };
            let notice = post.success_notice(candidate.to_str(), bp_str.as_deref());
            let swap_verified_rec = MigrationRecoveryRecord {
                version: 2,
                migration_id: Some(migration_id.clone()),
                state: "swap_verified".into(),
                target_data_dir: canon_target.to_string_lossy().into_owned(),
                target_parent_dir: Some(canon_parent.to_string_lossy().into_owned()),
                backup_path: bp_str,
                source_path: Some(candidate.to_string_lossy().into_owned()),
                swap_result: SwapOutcomeRecord { ok: true, error: None },
                rollback_result: RollbackOutcomeRecord { attempted: false, ok: false, verified: false, error: None },
                pre_migration_inventory: base_opt,
                post_swap_inventory: Some(post),
                created_at: crate::sidecar::rfc3339_now(),
            };
            if let Err(persist_err) = ops.write_recovery_record(&recovery_path, &swap_verified_rec) {
                return Err(format_recovery_error_with_persist(&recovery_path, target_data_dir, Err(persist_err)));
            }
            clear_migration_control_files(ops, &pending_path, &recovery_path, "新目录已切入并校验通过")?;
            if let Ok(bytes) = serde_json::to_vec(&notice) {
                let _ = write_atomic_file(&notice_path, &bytes);
            }
            Ok(())
        }
        Err(swap_err) => {
            let _ = fs::remove_dir_all(&stage_wrapper);
            if let Some((backup_path, base)) = backup_info {
                match ops.rename_dir(&backup_path, target_data_dir) {
                    Ok(()) => {
                        let backup_still_exists = backup_path.try_exists().unwrap_or(true);
                        let verify_res = if backup_still_exists {
                            Err(format!("回滚后备份目录仍残留于 {}", backup_path.display()))
                        } else {
                            verify_dir_snapshot(target_data_dir, &base)
                        };
                        match verify_res {
                            Ok(()) => {
                                clear_migration_control_files(ops, &pending_path, &recovery_path, "已回滚并校验原目录完整")?;
                                let notice = json!({
                                    "success": false,
                                    "rolled_back": true,
                                    "verified_rollback": true,
                                    "error": format!("替换数据目录失败（{swap_err}），已回滚并校验原目录完整。"),
                                    "completed_at": crate::sidecar::rfc3339_now(),
                                });
                                if let Ok(bytes) = serde_json::to_vec(&notice) {
                                    let _ = write_atomic_file(&notice_path, &bytes);
                                }
                                Ok(())
                            }
                            Err(verify_err) => {
                                let rec = MigrationRecoveryRecord {
                                    version: 2,
                                    migration_id: Some(migration_id.clone()),
                                    state: "rollback_verification_failed".into(),
                                    target_data_dir: canon_target.to_string_lossy().into_owned(),
                                    target_parent_dir: Some(canon_parent.to_string_lossy().into_owned()),
                                    backup_path: backup_path.exists().then(|| backup_path.to_string_lossy().into_owned()),
                                    source_path: Some(candidate.to_string_lossy().into_owned()),
                                    swap_result: SwapOutcomeRecord { ok: false, error: Some(swap_err) },
                                    rollback_result: RollbackOutcomeRecord {
                                        attempted: true,
                                        ok: true,
                                        verified: false,
                                        error: Some(verify_err),
                                    },
                                    pre_migration_inventory: Some(base),
                                    post_swap_inventory: None,
                                    created_at: crate::sidecar::rfc3339_now(),
                                };
                                let persist_res = ops.write_recovery_record(&recovery_path, &rec);
                                Err(format_recovery_error_with_persist(&recovery_path, target_data_dir, persist_res))
                            }
                        }
                    }
                    Err(rb_err) => {
                        let rec = MigrationRecoveryRecord {
                            version: 2,
                            migration_id: Some(migration_id.clone()),
                            state: "rollback_failed".into(),
                            target_data_dir: canon_target.to_string_lossy().into_owned(),
                            target_parent_dir: Some(canon_parent.to_string_lossy().into_owned()),
                            backup_path: Some(backup_path.to_string_lossy().into_owned()),
                            source_path: Some(candidate.to_string_lossy().into_owned()),
                            swap_result: SwapOutcomeRecord { ok: false, error: Some(swap_err) },
                            rollback_result: RollbackOutcomeRecord {
                                attempted: true,
                                ok: false,
                                verified: false,
                                error: Some(rb_err),
                            },
                            pre_migration_inventory: Some(base),
                            post_swap_inventory: None,
                            created_at: crate::sidecar::rfc3339_now(),
                        };
                        let persist_res = ops.write_recovery_record(&recovery_path, &rec);
                        Err(format_recovery_error_with_persist(&recovery_path, target_data_dir, persist_res))
                    }
                }
            } else {
                let state = if target_data_dir.exists() {
                    "partial_swap_state"
                } else {
                    "swap_failed_empty_target"
                };
                let rec = MigrationRecoveryRecord {
                    version: 2,
                    migration_id: Some(migration_id.clone()),
                    state: state.into(),
                    target_data_dir: canon_target.to_string_lossy().into_owned(),
                    target_parent_dir: Some(canon_parent.to_string_lossy().into_owned()),
                    backup_path: None,
                    source_path: Some(candidate.to_string_lossy().into_owned()),
                    swap_result: SwapOutcomeRecord { ok: false, error: Some(swap_err) },
                    rollback_result: RollbackOutcomeRecord {
                        attempted: false,
                        ok: false,
                        verified: false,
                        error: None,
                    },
                    pre_migration_inventory: None,
                    post_swap_inventory: None,
                    created_at: crate::sidecar::rfc3339_now(),
                };
                let persist_res = ops.write_recovery_record(&recovery_path, &rec);
                Err(format_recovery_error_with_persist(&recovery_path, target_data_dir, persist_res))
            }
        }
    }
}

fn validate_recovery_binding(
    rec: &MigrationRecoveryRecord,
    target_data_dir: &Path,
    parent: &Path,
    tag: &str,
    pending_path: &Path,
) -> Result<Option<PathBuf>, PortableError> {
    let canon_parent = normalize_comparable(parent);
    let canon_target = normalize_target_path(target_data_dir).map_err(PortableError::storage)?;
    let rec_target = normalize_target_path(Path::new(&rec.target_data_dir))
        .map_err(|e| PortableError::storage(format!("恢复记录目标路径无效：{e}")))?;
    if !same_local_path(&rec_target, &canon_target) {
        return Err(PortableError::storage(format!(
            "恢复记录所属目标目录（{}）与当前数据目录（{}）不匹配，已拒绝修改任何目录。",
            rec.target_data_dir,
            target_data_dir.display()
        )));
    }
    if let Some(ref rec_parent) = rec.target_parent_dir {
        let norm_rec_parent = normalize_comparable(Path::new(rec_parent));
        if !same_local_path(&norm_rec_parent, &canon_parent) {
            return Err(PortableError::storage(format!(
                "恢复记录所属父目录（{}）与当前父目录（{}）不匹配，已拒绝修改任何目录。",
                rec_parent,
                parent.display()
            )));
        }
    } else if rec.version >= 2 {
        return Err(PortableError::storage("恢复记录缺少父目录绑定信息，已拒绝执行自动恢复。"));
    }

    if rec.version >= 2 && rec.migration_id.as_deref().map(str::trim).unwrap_or("").is_empty() {
        return Err(PortableError::storage("恢复记录缺少本次迁移标识，已拒绝执行自动恢复。"));
    }

    if pending_path.try_exists().map_err(|e| PortableError::storage(e.to_string()))? {
        regular(pending_path).map_err(PortableError::storage)?;
        let pending: PendingMigration = serde_json::from_slice(
            &fs::read(pending_path).map_err(|e| PortableError::storage(format!("无法读取待迁移关联记录：{e}")))?,
        )
        .map_err(|e| PortableError::storage(format!("待迁移关联记录损坏：{e}")))?;
        if let Some(ref p_target) = pending.target_data_dir {
            let norm_p_target = normalize_target_path(Path::new(p_target)).map_err(PortableError::storage)?;
            if !same_local_path(&norm_p_target, &canon_target) {
                return Err(PortableError::storage("待迁移计划与当前数据目录不匹配，已拒绝恢复。"));
            }
        }
        if let Some(ref p_mig) = pending.migration_id {
            if rec.migration_id.as_deref() != Some(p_mig.as_str()) {
                return Err(PortableError::storage(
                    "恢复记录与当前目录待迁移任务的迁移 ID 不匹配（可能误复制自其他迁移），已拒绝移动任何目录。",
                ));
            }
        }
        if let Some(ref p_bp) = pending.backup_path {
            match rec.backup_path.as_deref() {
                Some(rb) => {
                    let np = normalize_target_path(Path::new(p_bp)).map_err(PortableError::storage)?;
                    let nr = normalize_target_path(Path::new(rb)).map_err(PortableError::storage)?;
                    if !same_local_path(&np, &nr) {
                        return Err(PortableError::storage("恢复记录中的备份路径与本次迁移记录不一致，已拒绝恢复。"));
                    }
                }
                None => {
                    return Err(PortableError::storage("恢复记录缺少备份路径绑定，与本次迁移记录不一致，已拒绝恢复。"));
                }
            }
        }
        if let Some(ref r_src) = rec.source_path {
            let ns = normalize_comparable(Path::new(r_src));
            let np = normalize_comparable(Path::new(&pending.source_path));
            if !same_local_path(&ns, &np) {
                return Err(PortableError::storage("恢复记录中的迁移源路径与当前待迁移计划不一致，已拒绝恢复。"));
            }
        }
    }

    if let Some(ref bp_str) = rec.backup_path {
        let bp = PathBuf::from(bp_str);
        if bp.components().any(|c| matches!(c, Component::ParentDir)) || !bp.is_absolute() {
            return Err(PortableError::storage("恢复记录中的备份路径不是合法绝对路径，已拒绝恢复。"));
        }
        let bp_parent = bp
            .parent()
            .ok_or_else(|| PortableError::storage("恢复记录中的备份路径缺少父目录，已拒绝恢复。"))?;
        plain_parents(bp_parent, &mut HashSet::new()).map_err(PortableError::storage)?;
        let norm_bp_parent = strip_verbatim(fs::canonicalize(bp_parent).map_err(|e| PortableError::storage(e.to_string()))?);
        if !same_local_path(&norm_bp_parent, &canon_parent) {
            return Err(PortableError::storage(format!(
                "备份目录（{}）不在当前数据根父目录（{}）下，已拒绝移动跨库备份。",
                bp.display(),
                parent.display()
            )));
        }
        let expected_prefix = format!("{tag}.migrated-backup-");
        let valid_name = bp
            .file_name()
            .and_then(|n| n.to_str())
            .is_some_and(|n| n.starts_with(&expected_prefix));
        if !valid_name {
            return Err(PortableError::storage("恢复记录中的备份目录命名不符合当前库规范，已拒绝恢复。"));
        }
        let canon_bp = normalize_target_path(&bp).map_err(PortableError::storage)?;
        if same_local_path(&canon_bp, &canon_target) {
            return Err(PortableError::storage("备份目录与目标数据目录路径冲突，已拒绝恢复。"));
        }
        if bp.try_exists().map_err(|e| PortableError::storage(e.to_string()))? {
            regular(&bp).map_err(PortableError::storage)?;
        }
        return Ok(Some(canon_bp));
    }

    Ok(None)
}

fn validate_recovery_consistency(
    rec: &MigrationRecoveryRecord,
    validated_backup: Option<&Path>,
    recovery_path: &Path,
    target_data_dir: &Path,
) -> Result<(), PortableError> {
    if rec.version != 2 {
        return Err(PortableError::storage(format!(
            "恢复记录版本不受支持（version={}），已阻止放行并保留现场。恢复状态文件：{}，目标目录：{}",
            rec.version,
            recovery_path.display(),
            target_data_dir.display()
        )));
    }
    let has_backup_ref = validated_backup.is_some() || rec.backup_path.is_some();
    let backup_loc = validated_backup
        .map(|p| format!("{}（{}）", p.display(), if p.is_dir() { "备份目录存在" } else { "备份目录不存在" }))
        .or_else(|| rec.backup_path.as_deref().map(str::to_string))
        .unwrap_or_else(|| "未记录备份路径".into());

    if rec.state == "swap_verified" {
        if !rec.swap_result.ok || rec.post_swap_inventory.is_none() {
            return Err(PortableError::storage(format!(
                "恢复记录状态为 swap_verified，但缺少切入校验清单或成功标记；已阻止放行并保留现场。\n目标目录：{}\n原数据备份位置：{}\n恢复状态文件：{}",
                target_data_dir.display(),
                backup_loc,
                recovery_path.display()
            )));
        }
        if has_backup_ref && rec.pre_migration_inventory.is_none() {
            return Err(PortableError::storage(format!(
                "恢复记录记录了原数据备份位置，但缺少迁移前原库清单（pre_migration_inventory）；已阻止放行并保留现场。\n目标目录：{}\n原数据备份位置：{}\n恢复状态文件：{}",
                target_data_dir.display(),
                backup_loc,
                recovery_path.display()
            )));
        }
        return Ok(());
    }

    let known_no_prior = matches!(
        rec.state.as_str(),
        "migration_in_progress" | "post_swap_verification_failed" | "partial_swap_state" | "swap_failed_empty_target"
    );
    let known_with_prior = known_no_prior
        || matches!(
            rec.state.as_str(),
            "backup_failed_uncertain_state" | "rollback_verification_failed" | "rollback_failed"
        );
    if !known_with_prior {
        return Err(PortableError::storage(format!(
            "恢复记录状态无效（{}），已阻止放行并保留现场。\n目标目录：{}\n原数据备份位置：{}\n恢复状态文件：{}",
            rec.state,
            target_data_dir.display(),
            backup_loc,
            recovery_path.display()
        )));
    }
    if rec.pre_migration_inventory.is_none()
        && (has_backup_ref
            || !known_no_prior
            || rec.rollback_result.attempted
            || rec.rollback_result.ok
            || rec.rollback_result.verified)
    {
        return Err(PortableError::storage(format!(
            "恢复记录缺少迁移前原库校验清单（pre_migration_inventory），无法确认原库是否已完整恢复；已阻断放行并保留全部恢复保护现场。\n目标目录：{}\n原数据备份位置：{}\n恢复状态文件：{}",
            target_data_dir.display(),
            backup_loc,
            recovery_path.display()
        )));
    }
    Ok(())
}

pub fn confirm_migration_recovery(target_data_dir: &Path, restore_backup: bool) -> Result<Value, PortableError> {
    let (parent, pending_path, notice_path, tag) = root_control_paths(target_data_dir).map_err(PortableError::storage)?;
    if !parent.exists() {
        return Ok(json!({ "recovered": false, "reason": "no_recovery_pending" }));
    }
    plain_parents(&parent, &mut HashSet::new()).map_err(PortableError::storage)?;
    let _mig_lock = acquire_migration_lock(&parent, &tag)?;
    let recovery_path = recovery_control_path(&parent, &tag);
    if !recovery_path.try_exists().map_err(|e| PortableError::storage(e.to_string()))? {
        return Ok(json!({ "recovered": false, "reason": "no_recovery_pending" }));
    }
    regular(&recovery_path).map_err(PortableError::storage)?;
    let rec: MigrationRecoveryRecord = serde_json::from_slice(
        &fs::read(&recovery_path).map_err(|e| PortableError::storage(format!("无法读取恢复状态文件：{e}")))?,
    )
    .map_err(|e| PortableError::storage(format!("恢复状态文件损坏：{e}")))?;

    let validated_backup = validate_recovery_binding(&rec, target_data_dir, &parent, &tag, &pending_path)?;
    validate_recovery_consistency(&rec, validated_backup.as_deref(), &recovery_path, target_data_dir)?;

    // Preflight before moving any directories. The actual removal checks again.
    can_remove_control_file(&pending_path, "待迁移计划").map_err(PortableError::storage)?;
    can_remove_control_file(&recovery_path, "恢复保护文件").map_err(PortableError::storage)?;
    let mut verified_swap_notice = None;
    if rec.state == "swap_verified" {
        let post = rec.post_swap_inventory.as_ref().ok_or_else(|| {
            PortableError::storage("恢复记录缺少新目录校验清单，已阻止放行。")
        })?;
        if verify_dir_snapshot(target_data_dir, &post.snapshot).is_ok() {
            let mut notice = post.success_notice(rec.source_path.as_deref(), rec.backup_path.as_deref());
            if post.targets.is_none() || post.scripts.is_none() {
                // Older journals lack counts. Only inspect the verified target, never the source.
                let args = ["--inspect".into(), target_data_dir.to_string_lossy().into_owned()];
                if let Ok(info) = run_root_inspect(&args) {
                    for key in ["targets", "scripts"] {
                        if let Some(count) = info.get(key).and_then(Value::as_u64) {
                            notice[key] = json!(count);
                        }
                    }
                }
            }
            verified_swap_notice = Some(notice);
        }
    }

    if verified_swap_notice.is_none() {
        if let Some(ref base) = rec.pre_migration_inventory {
            let mut quarantine = None;
            if restore_backup && verify_dir_snapshot(target_data_dir, base).is_err() {
                if let Some(ref bp) = validated_backup {
                    if !bp.is_dir() {
                        return Err(PortableError::storage(format!("原数据备份目录不存在：{}", bp.display())));
                    }
                    verify_dir_snapshot(bp, base)
                        .map_err(|e| PortableError::storage(format!("备份目录校验未通过，未执行恢复：{e}")))?;
                    if target_data_dir.try_exists().map_err(|e| PortableError::storage(format!(
                        "无法检查恢复目标目录 {}：{e}", target_data_dir.display()
                    )))? {
                        regular(target_data_dir).map_err(PortableError::storage)?;
                        ensure_target_unlocked(target_data_dir).map_err(PortableError::storage)?;
                        let q = parent.join(format!(".{tag}.interrupted-swap-{}", uuid::Uuid::new_v4()));
                        fs::rename(target_data_dir, &q)
                            .map_err(|e| PortableError::storage(format!("移开中断切换后的残留目录失败：{e}")))?;
                        quarantine = Some(q);
                    }
                    if let Err(restore_err) = fs::rename(bp, target_data_dir) {
                        let outcome = match quarantine.as_ref() {
                            Some(q) => match fs::rename(q, target_data_dir) {
                                Ok(()) => "已将隔离目录移回原位置。".to_owned(),
                                Err(undo_err) => format!(
                                    "隔离目录移回失败：{undo_err}。请保留现场，勿覆盖任何目录。\n隔离目录：{}",
                                    q.display()
                                ),
                            },
                            None => "恢复前目标目录不存在。".to_owned(),
                        };
                        return Err(PortableError::storage(format!(
                            "从备份恢复数据目录失败：{restore_err}\n{outcome}\n备份目录：{}\n目标目录：{}\n恢复状态文件：{}",
                            bp.display(), target_data_dir.display(), recovery_path.display()
                        )));
                    }
                }
            }
            // Keep the displaced directory until the restored root has passed its full inventory check.
            verify_dir_snapshot(target_data_dir, base).map_err(|e| {
                let retained = quarantine.as_ref()
                    .map(|q| format!("\n已保留隔离目录：{}", q.display()))
                    .unwrap_or_default();
                PortableError::storage(format!("目标数据目录尚未恢复到迁移前完整状态：{e}{retained}"))
            })?;
            if let Some(q) = quarantine {
                fs::remove_dir_all(&q).map_err(|e| PortableError::storage(format!(
                    "原目录已恢复并校验通过，但清理隔离目录失败：{e}\n隔离目录：{}\n恢复保护已保留，请核对后再次确认。",
                    q.display()
                )))?;
            }
        } else if target_data_dir.exists() {
            return Err(PortableError::storage(format!(
                "发现异常残留目录 {}，请先清理后再确认恢复。",
                target_data_dir.display()
            )));
        }
    }

    // Clear the pending schedule BEFORE removing recovery protection so a failed/interrupted cleanup never replays migration.
    remove_control_file_checked(&mut |p| fs::remove_file(p).map_err(|e| e.to_string()), &pending_path, "待迁移计划")
        .map_err(PortableError::storage)?;
    remove_control_file_checked(&mut |p| fs::remove_file(p).map_err(|e| e.to_string()), &recovery_path, "恢复保护文件")
        .map_err(PortableError::storage)?;

    let notice = verified_swap_notice.unwrap_or_else(|| json!({
        "success": false,
        "rolled_back": true,
        "verified_rollback": true,
        "error": "已完成迁移异常恢复校验，现可正常启动。",
        "completed_at": crate::sidecar::rfc3339_now(),
    }));
    if let Ok(bytes) = serde_json::to_vec(&notice) {
        let _ = write_atomic_file(&notice_path, &bytes);
    }
    Ok(json!({ "recovered": true, "target_data_dir": target_data_dir.to_string_lossy() }))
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

        apply_pending_migration(&active_data, true, None).unwrap();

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
            let apply_err = apply_pending_migration(&active_data, false, None).unwrap_err();
            assert!(apply_err.contains("正在进行"), "unexpected err: {apply_err}");
            assert!(pending_file.exists(), "busy lock must leave pending file untouched");
        }

        fs::remove_dir_all(workspace).unwrap();
    }

    struct HookedSwapOps<F> {
        handler: F,
    }

    impl<F> StageSwapOps for HookedSwapOps<F>
    where
        F: Fn(&Path, &Path) -> Result<(), String>,
    {
        fn stage_copy(
            &self,
            source: &Path,
            stage_data: &Path,
            _target_data_dir: &Path,
            portable: bool,
            _weights_dir: Option<&Path>,
        ) -> Result<Value, String> {
            fs::create_dir_all(stage_data).map_err(|e| e.to_string())?;
            if source.join("config.json").exists() {
                fs::copy(source.join("config.json"), stage_data.join("config.json")).map_err(|e| e.to_string())?;
            }
            fs::write(stage_data.join("migrated.txt"), b"new-data").map_err(|e| e.to_string())?;
            if portable {
                ensure_portable_layout(stage_data)?;
            }
            Ok(json!({ "targets": 0, "scripts": 0, "files_verified": 2 }))
        }

        fn rename_dir(&self, from: &Path, to: &Path) -> Result<(), String> {
            (self.handler)(from, to)
        }
    }

    fn seed_valid_old_config(dir: &Path) {
        fs::create_dir_all(dir).unwrap();
        fs::write(
            dir.join("config.json"),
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
            })
            .to_string(),
        )
        .unwrap();
    }

    #[test]
    fn failed_swap_verified_rollback_allows_startup_and_corrupted_rollback_blocks_startup() {
        let workspace = std::env::temp_dir().join(uuid::Uuid::new_v4().to_string());
        let old_root = workspace.join("old-data");
        let kit = workspace.join("kit");
        let active = kit.join("data");
        seed_valid_old_config(&old_root);
        fs::create_dir_all(&active).unwrap();
        fs::write(active.join("original.txt"), b"keep-me").unwrap();

        // Path 2: Swap fails, rollback succeeds and passes verification -> allows startup + verified_rollback=true
        schedule_data_migration(&active, Some(old_root.to_str().unwrap())).unwrap();
        let ops_ok_rb = HookedSwapOps {
            handler: |from: &Path, to: &Path| {
                if from.file_name().and_then(|s| s.to_str()) == Some("data")
                    && from.parent().and_then(|p| p.file_name()).and_then(|s| s.to_str()).is_some_and(|s| s.contains(".stage-"))
                {
                    return Err("模拟替换冲突".into());
                }
                fs::rename(from, to).map_err(|e| e.to_string())
            },
        };
        apply_pending_migration_with(&active, true, None, &ops_ok_rb).unwrap();
        assert_eq!(fs::read(active.join("original.txt")).unwrap(), b"keep-me");
        let notice = consume_migration_notice(&active, true).unwrap()["notice"].clone();
        assert_eq!(notice["success"], json!(false));
        assert_eq!(notice["rolled_back"], json!(true));
        assert_eq!(notice["verified_rollback"], json!(true));

        // Path 3b: Swap fails, rollback rename succeeds BUT target contents were tampered/incomplete -> blocks startup!
        schedule_data_migration(&active, Some(old_root.to_str().unwrap())).unwrap();
        let ops_bad_rb_verify = HookedSwapOps {
            handler: |from: &Path, to: &Path| {
                if from.file_name().and_then(|s| s.to_str()) == Some("data")
                    && from.parent().and_then(|p| p.file_name()).and_then(|s| s.to_str()).is_some_and(|s| s.contains(".stage-"))
                {
                    return Err("模拟替换失败".into());
                }
                fs::rename(from, to).map_err(|e| e.to_string())?;
                if to == active {
                    fs::write(to.join("original.txt"), b"CORRUPTED").map_err(|e| e.to_string())?;
                }
                Ok(())
            },
        };
        let err = apply_pending_migration_with(&active, true, None, &ops_bad_rb_verify).unwrap_err();
        assert!(err.contains(MIGRATION_RECOVERY_PREFIX));
        assert!(err.contains("校验未通过"));
        // Subsequent startup MUST stay blocked until recovery confirmation!
        let err2 = apply_pending_migration(&active, true, None).unwrap_err();
        assert!(err2.contains(MIGRATION_RECOVERY_PREFIX));

        fs::remove_dir_all(workspace).unwrap();
    }

    #[test]
    fn failed_swap_and_failed_rollback_blocks_startup_and_empty_root_until_confirmed() {
        let workspace = std::env::temp_dir().join(uuid::Uuid::new_v4().to_string());
        let old_root = workspace.join("old-data");
        let kit = workspace.join("kit");
        let active = kit.join("data");
        seed_valid_old_config(&old_root);
        fs::create_dir_all(&active).unwrap();
        fs::write(active.join("precious.db"), b"important-v1").unwrap();

        schedule_data_migration(&active, Some(old_root.to_str().unwrap())).unwrap();
        let ops_fail_both = HookedSwapOps {
            handler: |from: &Path, to: &Path| {
                // Only backup rename (from == active) succeeds; stage->target and backup->target both fail!
                if from == active {
                    return fs::rename(from, to).map_err(|e| e.to_string());
                }
                Err("模拟目录被句柄占用".into())
            },
        };
        let err = apply_pending_migration_with(&active, true, None, &ops_fail_both).unwrap_err();
        assert!(err.contains(MIGRATION_RECOVERY_PREFIX));
        assert!(err.contains("回滚失败"));
        assert!(!active.exists(), "must not recreate empty target root");

        let rec_path = kit.join(".data.migration-recovery.json");
        assert!(rec_path.is_file());
        let rec: MigrationRecoveryRecord = serde_json::from_slice(&fs::read(&rec_path).unwrap()).unwrap();
        assert_eq!(rec.state, "rollback_failed");
        let backup_path = PathBuf::from(rec.backup_path.as_ref().unwrap());
        assert_eq!(fs::read(backup_path.join("precious.db")).unwrap(), b"important-v1");

        // Retry startup BEFORE recovery confirmation -> still blocked & active dir still absent!
        let err_second_boot = apply_pending_migration(&active, true, None).unwrap_err();
        assert!(err_second_boot.contains(MIGRATION_RECOVERY_PREFIX));
        assert!(!active.exists());

        // Confirm recovery with restore_backup=true -> restores & verifies original data, removes lock marker!
        let restored = confirm_migration_recovery(&active, true).unwrap();
        assert_eq!(restored["recovered"], json!(true));
        assert_eq!(fs::read(active.join("precious.db")).unwrap(), b"important-v1");
        assert!(!rec_path.exists());
        apply_pending_migration(&active, true, None).unwrap();

        fs::remove_dir_all(workspace).unwrap();
    }

    #[test]
    fn startup_lock_blocks_concurrent_instance_across_backup_and_swap_phases() {
        let workspace = std::env::temp_dir().join(uuid::Uuid::new_v4().to_string());
        let old_root = workspace.join("old-data");
        let kit = workspace.join("kit");
        let active = kit.join("data");
        seed_valid_old_config(&old_root);
        fs::create_dir_all(&active).unwrap();
        fs::write(active.join("marker.txt"), b"v1").unwrap();
        schedule_data_migration(&active, Some(old_root.to_str().unwrap())).unwrap();

        let (tx_mid, rx_mid) = std::sync::mpsc::channel();
        let (tx_go, rx_go) = std::sync::mpsc::channel();
        let active_clone = active.clone();
        let worker = std::thread::spawn(move || {
            let ops = HookedSwapOps {
                handler: |from: &Path, to: &Path| {
                    let res = fs::rename(from, to).map_err(|e| e.to_string());
                    if from == active_clone {
                        // Target is now renamed to backup and absent; notify second instance!
                        tx_mid.send(()).unwrap();
                        rx_go.recv().unwrap();
                    }
                    res
                },
            };
            apply_pending_migration_with(&active_clone, true, None, &ops)
        });

        rx_mid.recv().unwrap();
        assert!(!active.exists(), "worker just renamed active to backup");
        let err = apply_pending_migration(&active, true, None).unwrap_err();
        assert!(err.contains("正在进行"));
        assert!(!active.exists(), "blocked second instance must not recreate empty data root");
        tx_go.send(()).unwrap();

        worker.join().unwrap().unwrap();
        assert!(active.join("migrated.txt").is_file());
        fs::remove_dir_all(workspace).unwrap();
    }

    #[test]
    fn fresh_startup_allows_nonexistent_nested_parent_and_blocks_contended_lock() {
        let workspace = std::env::temp_dir().join(uuid::Uuid::new_v4().to_string());
        let nested_data = workspace.join("not-created-yet").join("sub").join("data");
        assert!(!nested_data.parent().unwrap().exists());
        apply_pending_migration(&nested_data, true, None).unwrap();
        ensure_portable_layout(&nested_data).unwrap();
        assert!(nested_data.join("portable-layout.json").is_file());
        fs::remove_dir_all(workspace).unwrap();
    }

    #[test]
    fn process_crash_mid_swap_and_recovery_write_failure_both_block_startup_and_preserve_backup() {
        struct CrashOps {
            active: PathBuf,
            crash_on_swap: bool,
            fail_recovery_update: bool,
            writes_seen: std::sync::atomic::AtomicUsize,
        }
        impl StageSwapOps for CrashOps {
            fn stage_copy(
                &self,
                _source: &Path,
                stage_data: &Path,
                _target_data_dir: &Path,
                portable: bool,
                _weights_dir: Option<&Path>,
            ) -> Result<Value, String> {
                fs::create_dir_all(stage_data).map_err(|e| e.to_string())?;
                fs::write(stage_data.join("new.txt"), b"v2").map_err(|e| e.to_string())?;
                if portable {
                    ensure_portable_layout(stage_data)?;
                }
                Ok(json!({ "targets": 0, "scripts": 0, "files_verified": 1 }))
            }
            fn rename_dir(&self, from: &Path, to: &Path) -> Result<(), String> {
                if from == self.active {
                    return fs::rename(from, to).map_err(|e| e.to_string());
                }
                if self.crash_on_swap {
                    panic!("SIMULATED_PROCESS_EXIT_BEFORE_ROLLBACK");
                }
                Err("模拟切换和回滚均失败".into())
            }
            fn write_recovery_record(&self, path: &Path, record: &MigrationRecoveryRecord) -> Result<(), String> {
                let n = self.writes_seen.fetch_add(1, std::sync::atomic::Ordering::SeqCst);
                if self.fail_recovery_update && n >= 1 {
                    return Err("模拟磁盘空间不足导致更新恢复记录失败".into());
                }
                persist_recovery_record(path, record)
            }
        }

        // Case A: Simulated abrupt termination after backup rename, before rollback ever starts.
        let ws1 = std::env::temp_dir().join(uuid::Uuid::new_v4().to_string());
        let old1 = ws1.join("old");
        let kit1 = ws1.join("kit1");
        let active1 = kit1.join("data");
        seed_valid_old_config(&old1);
        fs::create_dir_all(&active1).unwrap();
        fs::write(active1.join("important.dat"), b"original-1").unwrap();
        schedule_data_migration(&active1, Some(old1.to_str().unwrap())).unwrap();

        let crash_res = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
            let ops = CrashOps {
                active: active1.clone(),
                crash_on_swap: true,
                fail_recovery_update: false,
                writes_seen: std::sync::atomic::AtomicUsize::new(0),
            };
            let _ = apply_pending_migration_with(&active1, true, None, &ops);
        }));
        assert!(crash_res.is_err());
        assert!(!active1.exists(), "must stay absent until recovery confirmed");
        assert!(kit1.join(".data.migration-recovery.json").is_file());
        assert!(kit1.join(".data.pending-migration.json").is_file());

        let boot_err = apply_pending_migration(&active1, true, None).unwrap_err();
        assert!(boot_err.contains(MIGRATION_RECOVERY_PREFIX));
        assert!(!active1.exists());
        confirm_migration_recovery(&active1, true).unwrap();
        assert_eq!(fs::read(active1.join("important.dat")).unwrap(), b"original-1");
        assert!(!kit1.join(".data.migration-recovery.json").exists());
        assert!(!kit1.join(".data.pending-migration.json").exists());
        fs::remove_dir_all(ws1).unwrap();

        // Case B: Swap fails, rollback fails, AND updating recovery record ALSO fails.
        let ws2 = std::env::temp_dir().join(uuid::Uuid::new_v4().to_string());
        let old2 = ws2.join("old");
        let kit2 = ws2.join("kit2");
        let active2 = kit2.join("data");
        seed_valid_old_config(&old2);
        fs::create_dir_all(&active2).unwrap();
        fs::write(active2.join("important.dat"), b"original-2").unwrap();
        schedule_data_migration(&active2, Some(old2.to_str().unwrap())).unwrap();

        let ops_write_fail = CrashOps {
            active: active2.clone(),
            crash_on_swap: false,
            fail_recovery_update: true,
            writes_seen: std::sync::atomic::AtomicUsize::new(0),
        };
        let err = apply_pending_migration_with(&active2, true, None, &ops_write_fail).unwrap_err();
        assert!(err.contains(MIGRATION_RECOVERY_PREFIX));
        assert!(err.contains("写入/更新恢复状态文件失败"));
        assert!(!active2.exists());
        assert!(kit2.join(".data.migration-recovery.json").is_file());

        // Subsequent startup stays blocked and recovery still succeeds via pre-move durable journal!
        let err2 = apply_pending_migration(&active2, true, None).unwrap_err();
        assert!(err2.contains(MIGRATION_RECOVERY_PREFIX));
        assert!(!active2.exists());
        confirm_migration_recovery(&active2, true).unwrap();
        assert_eq!(fs::read(active2.join("important.dat")).unwrap(), b"original-2");
        assert!(!kit2.join(".data.migration-recovery.json").exists());
        assert!(!kit2.join(".data.pending-migration.json").exists());
        fs::remove_dir_all(ws2).unwrap();
    }

    #[test]
    fn recovery_rejects_mismatched_ab_kit_records_and_leaves_both_directories_untouched() {
        let workspace = std::env::temp_dir().join(uuid::Uuid::new_v4().to_string());
        let old_root = workspace.join("old");
        let kit_a = workspace.join("kit_a");
        let active_a = kit_a.join("data");
        let kit_b = workspace.join("kit_b");
        let active_b = kit_b.join("data");
        seed_valid_old_config(&old_root);
        fs::create_dir_all(&active_a).unwrap();
        fs::write(active_a.join("only_in_a.txt"), b"dataset-A").unwrap();
        fs::create_dir_all(&kit_b).unwrap();

        schedule_data_migration(&active_a, Some(old_root.to_str().unwrap())).unwrap();
        let active_a_clone = active_a.clone();
        let ops_fail_a = HookedSwapOps {
            handler: move |from: &Path, to: &Path| {
                if from == active_a_clone {
                    return fs::rename(from, to).map_err(|e| e.to_string());
                }
                Err("模拟切换和回滚均失败".into())
            },
        };
        let _ = apply_pending_migration_with(&active_a, true, None, &ops_fail_a).unwrap_err();

        let rec_a_path = kit_a.join(".data.migration-recovery.json");
        let mut rec_a: MigrationRecoveryRecord = serde_json::from_slice(&fs::read(&rec_a_path).unwrap()).unwrap();
        let backup_a = PathBuf::from(rec_a.backup_path.as_ref().unwrap());
        assert!(backup_a.join("only_in_a.txt").is_file());

        // Mismatch 1: Direct copy of A's recovery record into B.
        let rec_b_path = kit_b.join(".data.migration-recovery.json");
        fs::copy(&rec_a_path, &rec_b_path).unwrap();
        let err1 = confirm_migration_recovery(&active_b, true).unwrap_err();
        assert!(err1.message.contains("不匹配"), "err: {}", err1.message);
        assert!(backup_a.join("only_in_a.txt").is_file(), "A backup must stay untouched");
        assert!(!active_b.exists(), "B data must stay untouched");

        // Mismatch 2: Tampered target_data_dir pointing to B while backup_path still points to A.
        rec_a.target_data_dir = active_b.to_string_lossy().into_owned();
        rec_a.target_parent_dir = Some(kit_b.to_string_lossy().into_owned());
        fs::write(&rec_b_path, serde_json::to_vec(&rec_a).unwrap()).unwrap();
        let err2 = confirm_migration_recovery(&active_b, true).unwrap_err();
        assert!(err2.message.contains("跨库备份") || err2.message.contains("父目录"), "err: {}", err2.message);
        assert!(backup_a.join("only_in_a.txt").is_file(), "A backup must stay untouched");
        assert!(!active_b.exists(), "B data must stay untouched");

        // Clean B's bogus recovery file and verify genuine A recovery still succeeds cleanly.
        fs::remove_file(&rec_b_path).unwrap();
        confirm_migration_recovery(&active_a, true).unwrap();
        assert_eq!(fs::read(active_a.join("only_in_a.txt")).unwrap(), b"dataset-A");
        fs::remove_dir_all(workspace).unwrap();
    }

    #[test]
    fn recovery_blocks_missing_inventory_when_backup_exists_and_allows_clean_no_prior_case() {
        let workspace = std::env::temp_dir().join(uuid::Uuid::new_v4().to_string());
        let old_root = workspace.join("old");
        let kit = workspace.join("kit");
        let active = kit.join("data");
        seed_valid_old_config(&old_root);
        fs::create_dir_all(&active).unwrap();
        fs::write(active.join("keep.dat"), b"precious").unwrap();
        let inv = capture_dir_snapshot(&active).unwrap();

        let backup = kit.join("data.migrated-backup-test");
        fs::rename(&active, &backup).unwrap();

        let mig_id = uuid::Uuid::new_v4().to_string();
        let now = crate::sidecar::rfc3339_now();
        let pending_path = kit.join(".data.pending-migration.json");
        let recovery_path = kit.join(".data.migration-recovery.json");

        let pending = PendingMigration {
            source_path: old_root.to_string_lossy().into_owned(),
            scheduled_at: now.clone(),
            migration_id: Some(mig_id.clone()),
            target_data_dir: Some(active.to_string_lossy().into_owned()),
            backup_path: Some(backup.to_string_lossy().into_owned()),
        };
        write_atomic_file(&pending_path, &serde_json::to_vec(&pending).unwrap()).unwrap();

        // Missing pre_migration_inventory while backup_path is set must block both restore=true and restore=false.
        let broken_rec = MigrationRecoveryRecord {
            version: 2,
            migration_id: Some(mig_id.clone()),
            state: "migration_in_progress".into(),
            target_data_dir: active.to_string_lossy().into_owned(),
            target_parent_dir: Some(kit.to_string_lossy().into_owned()),
            backup_path: Some(backup.to_string_lossy().into_owned()),
            source_path: Some(old_root.to_string_lossy().into_owned()),
            swap_result: SwapOutcomeRecord { ok: false, error: Some("fixture".into()) },
            rollback_result: RollbackOutcomeRecord { attempted: false, ok: false, verified: false, error: None },
            pre_migration_inventory: None,
            post_swap_inventory: None,
            created_at: now.clone(),
        };
        persist_recovery_record(&recovery_path, &broken_rec).unwrap();

        for restore in [true, false] {
            let err = confirm_migration_recovery(&active, restore).unwrap_err();
            assert!(err.message.contains("pre_migration_inventory"), "err: {}", err.message);
            assert!(err.message.contains(&backup.to_string_lossy().to_string()), "err: {}", err.message);
            assert!(!active.exists(), "must not create target on blocked recovery");
            assert!(backup.join("keep.dat").is_file(), "backup must remain preserved");
            assert!(pending_path.is_file(), "pending file must remain preserved");
            assert!(recovery_path.is_file(), "recovery file must remain preserved");
            let boot_err = apply_pending_migration(&active, true, None).unwrap_err();
            assert!(boot_err.contains(MIGRATION_RECOVERY_PREFIX));
        }

        // State implying prior backup/rollback without inventory must also block even if backup_path is None.
        let mut bad_state_rec = broken_rec.clone();
        bad_state_rec.backup_path = None;
        bad_state_rec.state = "rollback_failed".into();
        let mut p_no_bp = pending.clone();
        p_no_bp.backup_path = None;
        write_atomic_file(&pending_path, &serde_json::to_vec(&p_no_bp).unwrap()).unwrap();
        persist_recovery_record(&recovery_path, &bad_state_rec).unwrap();
        let err_state = confirm_migration_recovery(&active, true).unwrap_err();
        assert!(err_state.message.contains("pre_migration_inventory"));
        assert!(recovery_path.is_file());

        // Restore complete inventory and verify genuine recovery succeeds.
        let mut good_rec = broken_rec;
        good_rec.pre_migration_inventory = Some(inv);
        write_atomic_file(&pending_path, &serde_json::to_vec(&pending).unwrap()).unwrap();
        persist_recovery_record(&recovery_path, &good_rec).unwrap();
        let ok = confirm_migration_recovery(&active, true).unwrap();
        assert_eq!(ok["recovered"], json!(true));
        assert_eq!(fs::read(active.join("keep.dat")).unwrap(), b"precious");
        assert!(!recovery_path.exists());
        assert!(!pending_path.exists());

        // Legitimate control case: migration started with NO prior original directory (backup_path=None, inventory=None).
        let kit_empty = workspace.join("kit_empty");
        let active_empty = kit_empty.join("data");
        fs::create_dir_all(&kit_empty).unwrap();
        let empty_rec_path = kit_empty.join(".data.migration-recovery.json");
        let empty_rec = MigrationRecoveryRecord {
            version: 2,
            migration_id: Some(uuid::Uuid::new_v4().to_string()),
            state: "migration_in_progress".into(),
            target_data_dir: active_empty.to_string_lossy().into_owned(),
            target_parent_dir: Some(kit_empty.to_string_lossy().into_owned()),
            backup_path: None,
            source_path: Some(old_root.to_string_lossy().into_owned()),
            swap_result: SwapOutcomeRecord { ok: false, error: Some("fixture".into()) },
            rollback_result: RollbackOutcomeRecord { attempted: false, ok: false, verified: false, error: None },
            pre_migration_inventory: None,
            post_swap_inventory: None,
            created_at: now,
        };
        persist_recovery_record(&empty_rec_path, &empty_rec).unwrap();
        let ok_empty = confirm_migration_recovery(&active_empty, false).unwrap();
        assert_eq!(ok_empty["recovered"], json!(true));
        assert!(!empty_rec_path.exists());

        fs::remove_dir_all(workspace).unwrap();
    }

    #[test]
    fn confirm_recovery_fails_when_pending_locked_and_keeps_protection() {
        let workspace = std::env::temp_dir().join(uuid::Uuid::new_v4().to_string());
        let old_root = workspace.join("old");
        let kit = workspace.join("kit");
        let active = kit.join("data");
        seed_valid_old_config(&old_root);
        fs::create_dir_all(&active).unwrap();
        fs::write(active.join("keep.dat"), b"original").unwrap();
        let inv = capture_dir_snapshot(&active).unwrap();

        let pending_path = kit.join(".data.pending-migration.json");
        let recovery_path = kit.join(".data.migration-recovery.json");
        let mig_id = uuid::Uuid::new_v4().to_string();
        let now = crate::sidecar::rfc3339_now();
        let pending = PendingMigration {
            source_path: old_root.to_string_lossy().into_owned(),
            scheduled_at: now.clone(),
            migration_id: Some(mig_id.clone()),
            target_data_dir: Some(active.to_string_lossy().into_owned()),
            backup_path: Some(kit.join("data.migrated-backup-test").to_string_lossy().into_owned()),
        };
        write_atomic_file(&pending_path, &serde_json::to_vec(&pending).unwrap()).unwrap();
        let rec = MigrationRecoveryRecord {
            version: 2,
            migration_id: Some(mig_id),
            state: "migration_in_progress".into(),
            target_data_dir: active.to_string_lossy().into_owned(),
            target_parent_dir: Some(kit.to_string_lossy().into_owned()),
            backup_path: pending.backup_path.clone(),
            source_path: Some(old_root.to_string_lossy().into_owned()),
            swap_result: SwapOutcomeRecord { ok: false, error: Some("fixture".into()) },
            rollback_result: RollbackOutcomeRecord { attempted: false, ok: false, verified: false, error: None },
            pre_migration_inventory: Some(inv),
            post_swap_inventory: None,
            created_at: now,
        };
        persist_recovery_record(&recovery_path, &rec).unwrap();

        // Hold pending_path open with FILE_SHARE_READ | FILE_SHARE_WRITE (no FILE_SHARE_DELETE)
        // so reading succeeds during binding check, and deletion fails at cleanup time.
        #[cfg(windows)]
        let held_handle = {
            use std::os::windows::fs::OpenOptionsExt;
            let mut opts = OpenOptions::new();
            opts.read(true).share_mode(0x1 | 0x2);
            Some(opts.open(&pending_path).unwrap())
        };
        #[cfg(not(windows))]
        let held_handle: Option<File> = {
            let mut perms = fs::metadata(&kit).unwrap().permissions();
            perms.set_readonly(true);
            fs::set_permissions(&kit, perms).unwrap();
            None
        };

        let err = confirm_migration_recovery(&active, false).unwrap_err();
        assert!(err.message.contains("待迁移计划"), "err: {}", err.message);
        assert!(recovery_path.is_file(), "recovery lock MUST remain when pending cleanup fails");
        assert!(pending_path.is_file(), "pending file remains");
        let boot_err = apply_pending_migration(&active, true, None).unwrap_err();
        assert!(boot_err.contains(MIGRATION_RECOVERY_PREFIX), "startup must stay blocked: {boot_err}");

        #[cfg(windows)]
        drop(held_handle);
        #[cfg(not(windows))]
        {
            drop(held_handle);
            let mut perms = fs::metadata(&kit).unwrap().permissions();
            perms.set_readonly(false);
            fs::set_permissions(&kit, perms).unwrap();
        }

        // Also verify read-only pending_path cannot be cleared and keeps recovery lock intact on Windows.
        #[cfg(windows)]
        {
            let mut ro = fs::metadata(&pending_path).unwrap().permissions();
            ro.set_readonly(true);
            fs::set_permissions(&pending_path, ro).unwrap();
            let ro_err = confirm_migration_recovery(&active, false).unwrap_err();
            assert!(ro_err.message.contains("待迁移计划"), "ro_err: {}", ro_err.message);
            assert!(recovery_path.is_file());
            assert!(pending_path.is_file());
            let mut rw = fs::metadata(&pending_path).unwrap().permissions();
            rw.set_readonly(false);
            fs::set_permissions(&pending_path, rw).unwrap();

            // A protected journal must not leave a half-cleared pair either.
            let original = fs::metadata(&recovery_path).unwrap().permissions();
            let mut protected = original.clone();
            protected.set_readonly(true);
            fs::set_permissions(&recovery_path, protected).unwrap();
            let result = confirm_migration_recovery(&active, false);
            fs::set_permissions(&recovery_path, original).unwrap();
            assert!(result.unwrap_err().message.contains("恢复保护文件"));
            assert!(pending_path.is_file());
            assert!(recovery_path.is_file());
        }

        let retried = confirm_migration_recovery(&active, false).unwrap();
        assert_eq!(retried["recovered"], json!(true));
        assert!(!recovery_path.exists());
        assert!(!pending_path.exists());
        assert_eq!(fs::read(active.join("keep.dat")).unwrap(), b"original");

        fs::remove_dir_all(workspace).unwrap();
    }

    #[test]
    fn apply_pending_migration_cleanup_order_and_interruption_across_all_three_paths() {
        #[derive(Clone, Copy)]
        enum PathMode {
            BackupNotExecuted,
            SwapSucceeded,
            RollbackSucceeded,
        }
        #[derive(Clone, Copy)]
        enum InjectFault {
            FailPendingDelete,
            FailRecoveryDeleteAfterPending,
        }
        struct CleanupFaultOps {
            active: PathBuf,
            mode: PathMode,
            fault: InjectFault,
            pending_name: String,
            recovery_name: String,
        }
        impl StageSwapOps for CleanupFaultOps {
            fn stage_copy(
                &self,
                _source: &Path,
                stage_data: &Path,
                _target_data_dir: &Path,
                portable: bool,
                _weights_dir: Option<&Path>,
            ) -> Result<Value, String> {
                fs::create_dir_all(stage_data).map_err(|e| e.to_string())?;
                fs::write(stage_data.join("migrated.txt"), b"new-v2").map_err(|e| e.to_string())?;
                if portable {
                    ensure_portable_layout(stage_data)?;
                }
                Ok(json!({ "targets": 0, "scripts": 0, "files_verified": 1 }))
            }
            fn rename_dir(&self, from: &Path, to: &Path) -> Result<(), String> {
                match self.mode {
                    PathMode::BackupNotExecuted => Err("模拟备份重命名失败".into()),
                    PathMode::SwapSucceeded => fs::rename(from, to).map_err(|e| e.to_string()),
                    PathMode::RollbackSucceeded => {
                        if from != self.active
                            && from.file_name().and_then(|s| s.to_str()) == Some("data")
                            && from.parent().and_then(|p| p.file_name()).and_then(|s| s.to_str()).is_some_and(|s| s.contains(".stage-"))
                        {
                            return Err("模拟切入失败".into());
                        }
                        fs::rename(from, to).map_err(|e| e.to_string())
                    }
                }
            }
            fn remove_file(&self, path: &Path) -> Result<(), String> {
                let fname = path.file_name().and_then(|s| s.to_str()).unwrap_or("");
                match self.fault {
                    InjectFault::FailPendingDelete if fname == self.pending_name => {
                        Err("模拟待迁移计划删除失败".into())
                    }
                    InjectFault::FailRecoveryDeleteAfterPending if fname == self.recovery_name => {
                        Err("模拟两次删除之间恢复保护删除失败".into())
                    }
                    _ => fs::remove_file(path).map_err(|e| e.to_string()),
                }
            }
        }

        for (idx, mode) in [
            PathMode::BackupNotExecuted,
            PathMode::SwapSucceeded,
            PathMode::RollbackSucceeded,
        ]
        .into_iter()
        .enumerate()
        {
            for (f_idx, fault) in [
                InjectFault::FailPendingDelete,
                InjectFault::FailRecoveryDeleteAfterPending,
            ]
            .into_iter()
            .enumerate()
            {
                let workspace = std::env::temp_dir().join(format!("cleanup-{idx}-{f_idx}-{}", uuid::Uuid::new_v4()));
                let old_root = workspace.join("old");
                let kit = workspace.join("kit");
                let active = kit.join("data");
                seed_valid_old_config(&old_root);
                fs::create_dir_all(&active).unwrap();
                fs::write(active.join("keep.txt"), b"old-v1").unwrap();
                schedule_data_migration(&active, Some(old_root.to_str().unwrap())).unwrap();

                let ops = CleanupFaultOps {
                    active: active.clone(),
                    mode,
                    fault,
                    pending_name: ".data.pending-migration.json".into(),
                    recovery_name: ".data.migration-recovery.json".into(),
                };
                let err = apply_pending_migration_with(&active, true, None, &ops).unwrap_err();
                assert!(err.contains(MIGRATION_RECOVERY_PREFIX), "err: {err}");

                let pending_path = kit.join(".data.pending-migration.json");
                let recovery_path = kit.join(".data.migration-recovery.json");
                assert!(recovery_path.is_file(), "recovery protection must stay on disk");
                match fault {
                    InjectFault::FailPendingDelete => {
                        assert!(pending_path.is_file(), "pending file remains when its deletion fails");
                    }
                    InjectFault::FailRecoveryDeleteAfterPending => {
                        assert!(!pending_path.exists(), "pending file MUST be deleted before recovery file");
                    }
                }

                // Subsequent startup stays blocked (never silently replays pending_path).
                let boot_err = apply_pending_migration(&active, true, None).unwrap_err();
                assert!(boot_err.contains(MIGRATION_RECOVERY_PREFIX), "boot_err: {boot_err}");

                // Recovery confirmation passes and cleans both files; target matches expected state.
                let confirmed = confirm_migration_recovery(&active, false).unwrap();
                assert_eq!(confirmed["recovered"], json!(true));
                assert!(!recovery_path.exists());
                assert!(!pending_path.exists());
                match mode {
                    PathMode::SwapSucceeded => assert!(active.join("migrated.txt").is_file()),
                    PathMode::BackupNotExecuted | PathMode::RollbackSucceeded => {
                        assert_eq!(fs::read(active.join("keep.txt")).unwrap(), b"old-v1");
                    }
                }
                apply_pending_migration(&active, true, None).unwrap();
                fs::remove_dir_all(workspace).unwrap();
            }
        }
    }

    #[test]
    fn confirm_recovery_restores_backup_when_killed_after_stage_rename_before_swap_verified() {
        let workspace = std::env::temp_dir().join(format!("st-crash-after-swap-{}", uuid::Uuid::new_v4()));
        let kit = workspace.join("kit");
        let active = kit.join("data");
        let backup = kit.join("data.migrated-backup-crash");
        let old_root = workspace.join("old-source");
        fs::create_dir_all(&backup).unwrap();
        fs::create_dir_all(&active).unwrap();
        fs::create_dir_all(&old_root).unwrap();
        fs::write(backup.join("keep.txt"), b"original-data").unwrap();
        fs::write(active.join("new_swapped.txt"), b"swapped-but-unverified").unwrap();

        let base_snap = capture_dir_snapshot(&backup).unwrap();
        let pending_path = kit.join(".data.pending-migration.json");
        let recovery_path = kit.join(".data.migration-recovery.json");
        let mig_id = uuid::Uuid::new_v4().to_string();
        write_atomic_file(
            &pending_path,
            &serde_json::to_vec(&PendingMigration {
                source_path: old_root.to_string_lossy().into_owned(),
                scheduled_at: crate::sidecar::rfc3339_now(),
                migration_id: Some(mig_id.clone()),
                target_data_dir: Some(normalize_target_path(&active).unwrap().to_string_lossy().into_owned()),
                backup_path: Some(normalize_target_path(&backup).unwrap().to_string_lossy().into_owned()),
            })
            .unwrap(),
        )
        .unwrap();
        persist_recovery_record(
            &recovery_path,
            &MigrationRecoveryRecord {
                version: 2,
                migration_id: Some(mig_id),
                state: "migration_in_progress".into(),
                target_data_dir: normalize_target_path(&active).unwrap().to_string_lossy().into_owned(),
                target_parent_dir: Some(normalize_comparable(&kit).to_string_lossy().into_owned()),
                backup_path: Some(normalize_target_path(&backup).unwrap().to_string_lossy().into_owned()),
                source_path: Some(old_root.to_string_lossy().into_owned()),
                swap_result: SwapOutcomeRecord { ok: false, error: Some("进程中断".into()) },
                rollback_result: RollbackOutcomeRecord { attempted: false, ok: false, verified: false, error: None },
                pre_migration_inventory: Some(base_snap),
                post_swap_inventory: None,
                created_at: crate::sidecar::rfc3339_now(),
            },
        )
        .unwrap();

        // restore_backup=false must reject unverified swapped target and keep everything intact.
        let err = confirm_migration_recovery(&active, false).unwrap_err();
        assert!(err.message.contains("迁移前完整状态"), "err: {}", err.message);
        assert!(recovery_path.is_file() && pending_path.is_file());
        assert!(backup.join("keep.txt").is_file() && active.join("new_swapped.txt").is_file());

        // restore_backup=true must quarantine swapped active, restore & verify backup, and clear controls.
        let res = confirm_migration_recovery(&active, true).unwrap();
        assert_eq!(res["recovered"], json!(true));
        assert_eq!(fs::read(active.join("keep.txt")).unwrap(), b"original-data");
        assert!(!active.join("new_swapped.txt").exists());
        assert!(!backup.exists() && !pending_path.exists() && !recovery_path.exists());
        apply_pending_migration(&active, false, None).unwrap();
        fs::remove_dir_all(workspace).unwrap();
    }
}
