using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AttachTool
{
    /// <summary>
    /// Per-user NAS settings shared by every attachment card: the upload folder (WebDAV address) in a small JSON file and the
    /// login in a DPAPI-protected file (only this Windows user can read it). Nothing of it goes into the project file.
    /// </summary>
    public static class NasSettings
    {
        private static string Dir => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ProjectManagementBoard");
        private static string SettingsPath => Path.Combine(Dir, "nas-settings.json");
        private static string CredPath => Path.Combine(Dir, "nas-cred.dat");

        private sealed class Data { public string UploadUrl { get; set; } = ""; }

        /// <summary>The folder uploads go to, always with a trailing slash; "" when not set up yet.</summary>
        public static string LoadUploadUrl()
        {
            try
            {
                var d = JsonSerializer.Deserialize<Data>(File.ReadAllText(SettingsPath));
                return Normalize(d?.UploadUrl ?? "");
            }
            catch { return ""; }
        }

        public static void Save(string uploadUrl, string user, string password)
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(new Data { UploadUrl = Normalize(uploadUrl) }));
            var raw = Encoding.UTF8.GetBytes($"{user}\n{password}");
            File.WriteAllBytes(CredPath, ProtectedData.Protect(raw, null, DataProtectionScope.CurrentUser));
        }

        public static (string User, string Password)? LoadCredential()
        {
            try
            {
                if (!File.Exists(CredPath)) return null;
                var raw = ProtectedData.Unprotect(File.ReadAllBytes(CredPath), null, DataProtectionScope.CurrentUser);
                var parts = Encoding.UTF8.GetString(raw).Split('\n', 2);
                return parts.Length == 2 && parts[0].Length > 0 ? (parts[0], parts[1]) : null;
            }
            catch { return null; }
        }

        public static bool IsConfigured => LoadUploadUrl().Length > 0 && LoadCredential() != null;

        private static string Normalize(string url)
        {
            url = url.Trim();
            return url.Length == 0 || url.EndsWith('/') ? url : url + "/";
        }
    }
}
