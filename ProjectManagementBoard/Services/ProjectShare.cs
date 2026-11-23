using System.IO;
using System.Text.Json;
using System.Windows.Threading;

namespace ProjectManagementBoard.Services
{
    /// <summary>
    /// The project file the board has open and whether it may be edited, for tools that keep files next to it
    /// (<c>IBoardToolProjectFile</c>). <see cref="Changed"/> fires after every change; docked cards forward it to their tool.
    /// </summary>
    public static class ProjectContext
    {
        public static string? FilePath { get; private set; }
        public static bool ReadOnly { get; private set; }

        public static event EventHandler? Changed;

        public static void Set(string? filePath, bool readOnly)
        {
            if (FilePath == filePath && ReadOnly == readOnly) return;
            FilePath = filePath;
            ReadOnly = readOnly;
            Changed?.Invoke(null, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Sharing one project file on a NAS: a lock file "A.pmb.lock" says who is editing (refreshed every minute, considered
    /// abandoned after 5 minutes without a refresh, e.g. after a crash), and the file's write time is remembered at open/save
    /// so a save never silently overwrites what someone else saved in the meantime.
    /// </summary>
    public sealed class ProjectShare
    {
        public sealed record LockInfo(string User, string Machine, DateTime SinceUtc, DateTime BeatUtc, string Session);

        private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(5);
        private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

        private readonly string _session = Guid.NewGuid().ToString("N");
        private readonly DispatcherTimer _beat = new() { Interval = TimeSpan.FromMinutes(1) };
        private string? _lockedPath;
        private DateTime _since;
        private DateTime? _knownWriteUtc;
        private long _knownLength;

        /// <summary>Someone else took the lock over (their "그래도 편집"); the board should switch to read-only.</summary>
        public event EventHandler<LockInfo>? LockLost;

        public ProjectShare()
        {
            _beat.Tick += (_, _) => Heartbeat();
        }

        public static string LockPathOf(string projectPath) => projectPath + ".lock";

        private static LockInfo? Read(string projectPath)
        {
            try
            {
                var p = LockPathOf(projectPath);
                if (!File.Exists(p)) return null;
                using var fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return JsonSerializer.Deserialize<LockInfo>(fs, Json);
            }
            catch (Exception) { return null; }   // unreadable or being written: treat as no lock
        }

        /// <summary>
        /// The live lock of someone else, or null: no lock, ours, abandoned (no refresh for 5 minutes), or left by the same
        /// Windows user on this same PC (a previous run that was closed abruptly, or another board window of ours).
        /// </summary>
        public LockInfo? ActiveLockByOther(string projectPath)
        {
            var info = Read(projectPath);
            if (info == null || IsMine(info)) return null;
            return DateTime.UtcNow - info.BeatUtc > StaleAfter ? null : info;
        }

        private bool IsMine(LockInfo info) =>
            info.Session == _session ||
            (string.Equals(info.User, Environment.UserName, StringComparison.OrdinalIgnoreCase) &&
             string.Equals(info.Machine, Environment.MachineName, StringComparison.OrdinalIgnoreCase));

        /// <summary>Takes (or takes over) the lock of <paramref name="projectPath"/>; releases the previous one.</summary>
        public bool TryLock(string projectPath)
        {
            if (_lockedPath != null && !string.Equals(_lockedPath, projectPath, StringComparison.OrdinalIgnoreCase)) Release();
            if (_lockedPath == null) _since = DateTime.UtcNow;
            _lockedPath = projectPath;
            bool ok = Write();
            _beat.Start();
            return ok;
        }

        private bool Write()
        {
            if (_lockedPath == null) return false;
            try
            {
                var now = DateTime.UtcNow;
                var info = new LockInfo(Environment.UserName, Environment.MachineName, _since, now, _session);
                File.WriteAllText(LockPathOf(_lockedPath), JsonSerializer.Serialize(info, Json));
                return true;
            }
            catch (Exception) { return false; }   // read-only share etc.: work without a lock
        }

        private void Heartbeat()
        {
            if (_lockedPath == null) { _beat.Stop(); return; }
            var info = Read(_lockedPath);
            if (info != null && !IsMine(info) && DateTime.UtcNow - info.BeatUtc <= StaleAfter)
            {
                _lockedPath = null;
                _beat.Stop();
                LockLost?.Invoke(this, info);
                return;
            }
            Write();
        }

        /// <summary>Deletes our lock file (on close, or when another project is opened).</summary>
        public void Release()
        {
            _beat.Stop();
            var path = _lockedPath;
            _lockedPath = null;
            if (path == null) return;
            try
            {
                var info = Read(path);
                if (info == null || IsMine(info)) File.Delete(LockPathOf(path));
            }
            catch (Exception) { /* the share went away; the lock goes stale on its own */ }
        }

        /// <summary>Call right after opening or writing the project file.</summary>
        public void RememberWrite(string projectPath)
        {
            try
            {
                var fi = new FileInfo(projectPath);
                _knownWriteUtc = fi.Exists ? fi.LastWriteTimeUtc : null;
                _knownLength = fi.Exists ? fi.Length : 0;
            }
            catch (Exception) { _knownWriteUtc = null; }
        }

        /// <summary>True when the file on disk is no longer the version we opened / last saved.</summary>
        public bool ChangedOnDisk(string projectPath)
        {
            if (_knownWriteUtc is not { } known) return false;
            try
            {
                var fi = new FileInfo(projectPath);
                return fi.Exists && (fi.LastWriteTimeUtc != known || fi.Length != _knownLength);
            }
            catch (Exception) { return false; }
        }

        /// <summary>"홍길동 (PC-01) · 14:02부터"</summary>
        public static string Describe(LockInfo info) =>
            $"{info.User} ({info.Machine}) · {info.SinceUtc.ToLocalTime():HH:mm}부터";
    }
}
