using System;
using System.IO;
using System.Reflection;
using Verse;

namespace NivarianBilibiliUplink
{
    // 主程序集零直接引用本体/RimUnity；待本体延迟程序集就绪后定点加载 Host 适配层。
    [StaticConstructorOnStartup]
    internal static class BilibiliUplinkHost
    {
        internal static bool Available { get; private set; }
        internal static string Error { get; private set; }

        static BilibiliUplinkHost()
        {
            try
            {
                if (!IsAssemblyLoaded("Nivarian_Race"))
                {
                    throw new InvalidOperationException("Nivarian_Race is not loaded.");
                }

                ModContentPack content = BilibiliUplinkMod.ContentPack;
                if (content == null)
                {
                    throw new InvalidOperationException("Mod content pack is not initialized.");
                }

                string hostPath = Path.Combine(content.RootDir, "1.7", "Host", "NivarianBilibiliUplink.Host.dll");
                if (!File.Exists(hostPath))
                {
                    throw new FileNotFoundException("Host assembly not found.", hostPath);
                }

                Assembly adapter = Assembly.LoadFrom(hostPath);
                Type tabAdapter = adapter.GetType("NivarianBilibiliUplink.BilibiliUplinkTabAdapter", true);
                MethodInfo install = tabAdapter.GetMethod("Install", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(ModContentPack) }, null);
                if (install == null)
                {
                    throw new MissingMethodException("NivarianBilibiliUplink.BilibiliUplinkTabAdapter", "Install");
                }

                install.Invoke(null, new object[] { content });
                Available = true;
            }
            catch (Exception error)
            {
                Available = false;
                Error = error.GetBaseException().Message;
                Log.Error("[Nivarian Bilibili Uplink] 本体上行链路适配接入失败：" + Error);
            }
        }

        private static bool IsAssemblyLoaded(string name)
        {
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (string.Equals(assembly.GetName().Name, name, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
