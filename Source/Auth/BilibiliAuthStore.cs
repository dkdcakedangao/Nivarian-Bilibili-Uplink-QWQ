using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Verse;

namespace NivarianBilibiliUplink
{
    internal sealed class BilibiliSessionSecret
    {
        public string SessData { get; set; }
        public string BiliJct { get; set; }
        public string DedeUserId { get; set; }
        public long SavedAtUnixSeconds { get; set; }

        public bool IsValid => !string.IsNullOrWhiteSpace(SessData);
    }

    // 登录凭证独立存于 %LOCALAPPDATA%\NivarianBilibiliUplink\session.bin，不随模组文件移动；
    // 通过 Windows DPAPI (CurrentUser) 加密，换机或换系统用户不可解密，绝不写入存档/设置/日志。
    internal static class BilibiliAuthStore
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("NivarianBilibiliUplink::Session::v1");

        internal static string StoreDirectory
        {
            get
            {
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrWhiteSpace(localAppData))
                {
                    localAppData = Path.GetTempPath();
                }

                return Path.Combine(localAppData, "NivarianBilibiliUplink");
            }
        }

        internal static string StoreFilePath => Path.Combine(StoreDirectory, "session.bin");

        internal static BilibiliSessionSecret Load()
        {
            if (!OperatingSystem.IsWindows())
            {
                return null;
            }

            string path = StoreFilePath;
            if (!File.Exists(path))
            {
                return null;
            }

            byte[] encrypted = null;
            byte[] plain = null;
            try
            {
                encrypted = File.ReadAllBytes(path);
                if (encrypted.Length == 0)
                {
                    return null;
                }

                plain = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
                string json = Encoding.UTF8.GetString(plain);
                BilibiliSessionSecret secret = JsonSerializer.Deserialize<BilibiliSessionSecret>(json);
                if (secret == null || !secret.IsValid)
                {
                    Delete();
                    return null;
                }

                return secret;
            }
            catch (Exception error)
            {
                // 严禁打印文件内容或凭证；解密失败（例如文件损坏或跨机器拷贝）直接销毁无效文件。
                Log.Warning("[Nivarian Bilibili Uplink] 本地加密凭证不可用，已自动清除 (" + error.GetType().Name + ")。");
                Delete();
                return null;
            }
            finally
            {
                if (plain != null) Array.Clear(plain, 0, plain.Length);
                if (encrypted != null) Array.Clear(encrypted, 0, encrypted.Length);
            }
        }

        internal static void Save(BilibiliSessionSecret secret)
        {
            if (secret == null || !secret.IsValid)
            {
                Delete();
                return;
            }

            if (!OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException("DPAPI encrypted session storage requires Windows.");
            }

            byte[] plain = null;
            byte[] encrypted = null;
            string dir = StoreDirectory;
            string path = StoreFilePath;
            string tmp = path + ".tmp";
            try
            {
                Directory.CreateDirectory(dir);
                string json = JsonSerializer.Serialize(secret);
                plain = Encoding.UTF8.GetBytes(json);
                encrypted = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
                File.WriteAllBytes(tmp, encrypted);
                if (File.Exists(path))
                {
                    File.Delete(path);
                }

                File.Move(tmp, path);
            }
            catch (Exception error)
            {
                SafeDeleteFile(tmp);
                throw new InvalidOperationException("Failed to save encrypted session (" + error.GetType().Name + ").");
            }
            finally
            {
                if (plain != null) Array.Clear(plain, 0, plain.Length);
                if (encrypted != null) Array.Clear(encrypted, 0, encrypted.Length);
            }
        }

        internal static void Delete()
        {
            SafeDeleteFile(StoreFilePath);
            SafeDeleteFile(StoreFilePath + ".tmp");
        }

        private static void SafeDeleteFile(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                return;
            }

            try
            {
                long length = new FileInfo(path).Length;
                if (length > 0 && length <= 65536)
                {
                    byte[] zeros = new byte[length];
                    File.WriteAllBytes(path, zeros);
                }
            }
            catch
            {
            }

            try
            {
                File.Delete(path);
            }
            catch (Exception error)
            {
                Log.Warning("[Nivarian Bilibili Uplink] 删除本地凭证文件失败 (" + error.GetType().Name + ")。");
            }
        }
    }
}
