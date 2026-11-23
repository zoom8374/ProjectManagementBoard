using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Windows.Media.Imaging;
using ProjectManagementBoard.Contracts;

namespace MailTool
{
    /// <summary>
    /// File side of the tool. Everything goes under the project's files folder ("A.pmb" → "A.files\mail\..."), so a project on
    /// a NAS share keeps its captures and attachments next to it for everyone. Nothing is ever deleted: removed items are moved
    /// to "A.files\_삭제됨\" where they can be recovered by hand.
    /// </summary>
    internal static class MailStore
    {
        public const string TrashFolder = "_삭제됨";

        public static string Root(string projectFile) => BoardProjectFiles.FolderOf(projectFile);

        public static string Full(string root, string relative) =>
            Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));

        /// <summary>Creates the mail's folder on first use: "mail/yyyyMMdd_HHmm_업체_제목_xxxx".</summary>
        public static string EnsureFolder(string root, MailEntry m)
        {
            if (m.Folder.Length == 0)
            {
                var parts = new[] { m.Date.ToString("yyyyMMdd_HHmm"), Clean(m.Company, 20), Clean(m.Subject, 40), m.Id.ToString("N")[..4] }
                    .Where(p => p.Length > 0);
                m.Folder = "mail/" + string.Join("_", parts);
            }
            var dir = Full(root, m.Folder);
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static string Clean(string s, int max)
        {
            var bad = Path.GetInvalidFileNameChars();
            var c = new string(s.Trim().Select(ch => bad.Contains(ch) || char.IsControl(ch) ? '_' : ch).ToArray()).Trim('.', ' ');
            return c.Length > max ? c[..max].TrimEnd() : c;
        }

        /// <summary>"사양서.pdf" → "사양서 (2).pdf" when the name is taken.</summary>
        public static string UniqueName(string dir, string name)
        {
            name = Clean(name, 120);
            if (name.Length == 0) name = "file";
            if (!File.Exists(Path.Combine(dir, name)) && !Directory.Exists(Path.Combine(dir, name))) return name;
            string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
            for (int i = 2; ; i++)
            {
                var n = $"{stem} ({i}){ext}";
                if (!File.Exists(Path.Combine(dir, n))) return n;
            }
        }

        /// <summary>Copies a file in (hashing it on the way). Runs on a worker thread.</summary>
        public static async Task<MailFile> CopyInAsync(string source, string dir)
        {
            var name = UniqueName(dir, Path.GetFileName(source));
            var target = Path.Combine(dir, name);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            const int chunk = 1 << 20;
            try
            {
                await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, chunk, useAsync: true))
                await using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, chunk, useAsync: true))
                {
                    var buf = new byte[chunk];
                    int n;
                    while ((n = await input.ReadAsync(buf.AsMemory(0, chunk))) > 0)
                    {
                        hash.AppendData(buf, 0, n);
                        await output.WriteAsync(buf.AsMemory(0, n));
                    }
                }
            }
            catch
            {
                try { File.Delete(target); } catch { /* best effort */ }
                throw;
            }
            var file = new MailFile
            {
                Name = name, Size = new FileInfo(target).Length, Sha256 = Convert.ToHexString(hash.GetHashAndReset()),
                AddedUtc = DateTime.UtcNow, AddedBy = Environment.UserName,
            };
            if (IsImage(name)) TryReadSize(target, file);
            return file;
        }

        /// <summary>Saves an image as PNG ("캡쳐_20261120_153012.png"). The bitmap must be frozen. Runs on a worker thread.</summary>
        public static MailFile SavePng(BitmapSource image, string dir, string prefix)
        {
            var name = UniqueName(dir, $"{prefix}_{DateTime.Now:yyyyMMdd_HHmmss}.png");
            var path = Path.Combine(dir, name);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(image));
            using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
                enc.Save(fs);
            string sha;
            using (var fs = File.OpenRead(path))
                sha = Convert.ToHexString(SHA256.HashData(fs));
            return new MailFile
            {
                Name = name, Size = new FileInfo(path).Length, Sha256 = sha, AddedUtc = DateTime.UtcNow, AddedBy = Environment.UserName,
                Width = image.PixelWidth, Height = image.PixelHeight,
            };
        }

        private static void TryReadSize(string path, MailFile file)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var frame = BitmapDecoder.Create(fs, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
                file.Width = frame.PixelWidth;
                file.Height = frame.PixelHeight;
            }
            catch (Exception) { /* not a readable image: shown as a plain file */ }
        }

        /// <summary>Moves a file or folder into "_삭제됨" (never deletes).</summary>
        public static void MoveToTrash(string root, string fullPath)
        {
            var trash = Path.Combine(root, TrashFolder);
            Directory.CreateDirectory(trash);
            var target = Path.Combine(trash, $"{DateTime.Now:yyyyMMdd_HHmmss}_{Path.GetFileName(fullPath.TrimEnd('\\', '/'))}");
            if (Directory.Exists(fullPath)) Directory.Move(fullPath, target);
            else if (File.Exists(fullPath)) File.Move(fullPath, target);
        }

        public static bool IsImage(string name) =>
            Path.GetExtension(name).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".tif" or ".tiff" or ".webp";

        public static void Open(string path) =>
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });

        public static void ShowInExplorer(string path)
        {
            if (Directory.Exists(path)) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
            else Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }

        public static string SizeText(long bytes) => bytes switch
        {
            < 1024 => $"{bytes} B",
            < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
            < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
            _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB",
        };
    }
}
