using System;
using System.IO;
using Verse;

namespace NivarianBilibiliUplink
{
    // 临时单视频缓存：退出、切换视频或启动时自动清理残余文件，避免堆积占用磁盘。
    internal static class BilibiliTempCache
    {
        private static readonly string CacheDirectory = Path.Combine(Path.GetTempPath(), "NivarianBilibiliUplink");
        private static bool initialized;

        internal static void EnsureInitialized()
        {
            if (initialized)
            {
                return;
            }

            initialized = true;
            Directory.CreateDirectory(CacheDirectory);
            ClearAll();
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        }

        internal static string CreatePartFilePath()
        {
            EnsureInitialized();
            return Path.Combine(CacheDirectory, "video_" + Guid.NewGuid().ToString("N") + ".part");
        }

        internal static string PromoteToMp4(string partPath)
        {
            string mp4Path = Path.ChangeExtension(partPath, ".mp4");
            if (File.Exists(mp4Path))
            {
                File.Delete(mp4Path);
            }

            File.Move(partPath, mp4Path);
            return mp4Path;
        }

        internal static void DeleteFileSafe(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return;
            }

            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception error)
            {
                Log.Warning("[Nivarian Bilibili Uplink] 清理临时缓存文件失败：" + error.Message);
            }
        }

        internal static void ClearAll()
        {
            try
            {
                if (!Directory.Exists(CacheDirectory))
                {
                    return;
                }

                foreach (string file in Directory.GetFiles(CacheDirectory))
                {
                    try
                    {
                        File.Delete(file);
                    }
                    catch
                    {
                        // 正在被系统句柄占用的旧文件留待下次启动清理，不阻塞当前流程。
                    }
                }
            }
            catch
            {
            }
        }

        private static void OnProcessExit(object sender, EventArgs e)
        {
            ClearAll();
        }
    }
}
