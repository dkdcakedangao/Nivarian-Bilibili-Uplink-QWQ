using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Nivarian_Race.Code.Defs;
using Nivarian_Race.Code.UI;
using RimWorld;
using UnityEngine;
using Verse;

namespace NivarianBilibiliUplink
{
    // Host 适配层：向本体上行链路公开 Def 注册表登记分页、语言重载补登，并挂接局部键盘快捷键拦截。
    public static class BilibiliUplinkTabAdapter
    {
        public const string TabDefName = "NBU_UplinkTab_Bilibili";
        private const int TabOrder = 80;
        private const string HarmonyId = "dkdcakedangao.NivarianBilibiliUplinkQWQ.Host";
        private static readonly FieldInfo ActiveWorkerField = AccessTools.Field(typeof(Window_UplinkResearch), "_activeWorker");
        private static readonly MethodInfo FindWorkerMethod = AccessTools.Method(typeof(Window_UplinkResearch), "FindWorker", new[] { typeof(NivarianUplinkTabDef) });

        private static ModContentPack modContentPack;
        private static bool subscribed;
        private static bool patched;

        public static void Install(ModContentPack content)
        {
            if (content != null)
            {
                modContentPack = content;
            }

            if (!subscribed)
            {
                UnityStubs.ModLoadingHooks.AfterAssembliesLoaded += OnAssembliesLoaded;
                subscribed = true;
            }

            InstallKeyShortcutPatch();
            BilibiliPipCoordinator.Install();

            string label = "NBU_UplinkTabLabel".Translate().ToString();
            NivarianUplinkTabDef existing = DefDatabase<NivarianUplinkTabDef>.GetNamedSilentFail(TabDefName);
            if (existing != null)
            {
                existing.label = label;
                if (modContentPack != null)
                {
                    existing.modContentPack = modContentPack;
                }
                NivarianUplinkTabDef.RebuildSorted();
                return;
            }

            DefDatabase<NivarianUplinkTabDef>.Add(new NivarianUplinkTabDef
            {
                defName = TabDefName,
                label = label,
                order = TabOrder,
                workerClass = typeof(BilibiliUplinkTabWorker),
                modContentPack = modContentPack
            });
            NivarianUplinkTabDef.RebuildSorted();
        }

        private static void InstallKeyShortcutPatch()
        {
            if (patched)
            {
                return;
            }

            patched = true;
            try
            {
                if (ActiveWorkerField == null)
                {
                    Log.Warning("[Nivarian Bilibili Uplink] 未找到本体 Window_UplinkResearch._activeWorker 字段，跳过快捷键补丁。");
                    return;
                }

                Harmony harmony = new Harmony(HarmonyId);
                MethodInfo highPriority = AccessTools.Method(typeof(WindowStack), nameof(WindowStack.HandleEventsHighPriority));
                MethodInfo keysPrefix = AccessTools.Method(typeof(BilibiliUplinkTabAdapter), nameof(HandleUplinkKeysPrefix));
                if (highPriority != null && keysPrefix != null)
                {
                    harmony.Patch(highPriority, prefix: new HarmonyMethod(keysPrefix));
                }

                // Window.InnerWindowOnGUI 在窗内也会独立调用 Notify_PressedAccept，必须直接拦截该入口彻底禁用回车关窗。
                MethodInfo notifyAccept = AccessTools.Method(typeof(WindowStack), nameof(WindowStack.Notify_PressedAccept));
                MethodInfo acceptPrefix = AccessTools.Method(typeof(BilibiliUplinkTabAdapter), nameof(BlockUplinkAcceptClosePrefix));
                if (notifyAccept != null && acceptPrefix != null)
                {
                    harmony.Patch(notifyAccept, prefix: new HarmonyMethod(acceptPrefix));
                }
            }
            catch (Exception error)
            {
                Log.Warning("[Nivarian Bilibili Uplink] 快捷键拦截补丁安装失败，将仅使用基础界面交互：" + error.Message);
            }
        }

        // 无论来自 HandleEventsHighPriority 还是 Window.InnerWindowOnGUI，仅当本分页所在上行链路是首个响应 Accept 的窗口时才拦截。
        private static bool BlockUplinkAcceptClosePrefix()
        {
            BilibiliUplinkTabWorker activeWorker = TryGetTopAcceptTargetWorker();
            if (activeWorker == null)
            {
                return true;
            }

            ConsumeAcceptAndMaybeSubmit(Event.current, activeWorker);
            return false;
        }

        // 在 WindowStack 回车关窗与 TimeControls 空格暂停游戏之前拦截本分页快捷键。
        private static void HandleUplinkKeysPrefix()
        {
            Event ev = Event.current;
            if (ev == null || ev.type != EventType.KeyDown)
            {
                return;
            }

            bool isEnter = ev.keyCode == KeyCode.Return || ev.keyCode == KeyCode.KeypadEnter;
            if (isEnter || KeyBindingDefOf.Accept.KeyDownEvent)
            {
                BilibiliUplinkTabWorker acceptWorker = TryGetTopAcceptTargetWorker();
                if (acceptWorker != null)
                {
                    ConsumeAcceptAndMaybeSubmit(ev, acceptWorker);
                }

                return;
            }

            BilibiliUplinkTabWorker activeWorker = TryGetActiveTopWorker();
            if (activeWorker == null)
            {
                return;
            }

            bool urlFocused = IsUrlFieldFocused(activeWorker);
            TryHandlePlaybackShortcuts(ev, urlFocused);
        }

        internal static bool TryHandlePlaybackShortcuts(Event ev, bool urlFocused)
        {
            if (ev == null || ev.type != EventType.KeyDown || urlFocused || GUIUtility.keyboardControl != 0 || ev.control || ev.alt || ev.shift)
            {
                return false;
            }

            BilibiliPlaybackController controller = BilibiliPlaybackController.Instance;
            if (!controller.HasActiveMedia)
            {
                return false;
            }

            if (ev.keyCode == KeyCode.Space)
            {
                controller.TogglePlayPause();
                ev.Use();
                return true;
            }

            if (ev.keyCode == KeyCode.LeftArrow)
            {
                controller.SeekRelative(-5.0);
                ev.Use();
                return true;
            }

            if (ev.keyCode == KeyCode.RightArrow)
            {
                controller.SeekRelative(5.0);
                ev.Use();
                return true;
            }

            return false;
        }

        private static void ConsumeAcceptAndMaybeSubmit(Event ev, BilibiliUplinkTabWorker activeWorker)
        {
            bool isEnter = ev != null && (ev.keyCode == KeyCode.Return || ev.keyCode == KeyCode.KeypadEnter);
            bool urlFocused = IsUrlFieldFocused(activeWorker);
            ev?.Use();
            if (isEnter && urlFocused)
            {
                activeWorker.SubmitUrlFromKeyboard();
            }
        }

        private static bool IsUrlFieldFocused(BilibiliUplinkTabWorker activeWorker)
        {
            return activeWorker.IsUrlFocused
                || string.Equals(GUI.GetNameOfFocusedControl(), BilibiliUplinkPanel.UrlFieldControlName, StringComparison.Ordinal);
        }

        private static BilibiliUplinkTabWorker TryGetTopAcceptTargetWorker()
        {
            WindowStack stack = Find.WindowStack;
            if (ActiveWorkerField == null || stack == null)
            {
                return null;
            }

            IList<Window> windows = stack.Windows;
            for (int i = windows.Count - 1; i >= 0; i--)
            {
                Window w = windows[i];
                if ((w.closeOnAccept || w.forceCatchAcceptAndCancelEventEvenIfUnfocused) && stack.GetsInput(w))
                {
                    return w is Window_UplinkResearch uplink
                        ? ActiveWorkerField.GetValue(uplink) as BilibiliUplinkTabWorker
                        : null;
                }
            }

            return null;
        }

        internal static bool IsBilibiliTabVisible()
        {
            if (ActiveWorkerField == null || Find.WindowStack == null)
            {
                return false;
            }

            Window_UplinkResearch window = Find.WindowStack.WindowOfType<Window_UplinkResearch>();
            if (window == null)
            {
                return false;
            }

            return ActiveWorkerField.GetValue(window) is BilibiliUplinkTabWorker;
        }

        internal static bool OpenBilibiliTab()
        {
            if (!MainButtonWorker_UplinkResearch.IsBeaconBuilt())
            {
                MainButtonWorker_UplinkResearch.NotifyNeedBeacon();
                return false;
            }

            NivarianUplinkTabDef tabDef = DefDatabase<NivarianUplinkTabDef>.GetNamedSilentFail(TabDefName);
            if (tabDef == null || FindWorkerMethod == null || Find.WindowStack == null)
            {
                return false;
            }

            Window_UplinkResearch window = Find.WindowStack.WindowOfType<Window_UplinkResearch>();
            bool created = window == null;
            if (created)
            {
                window = new Window_UplinkResearch();
            }

            BilibiliUplinkTabWorker worker = FindWorkerMethod.Invoke(window, new object[] { tabDef }) as BilibiliUplinkTabWorker;
            if (worker == null || !worker.ActivateSelf())
            {
                Log.Warning("[Nivarian Bilibili Uplink] 未能激活上行链路哔哩哔哩分页。");
                return false;
            }

            if (created)
            {
                Find.WindowStack.Add(window);
            }
            else
            {
                Find.WindowStack.Notify_ClickedInsideWindow(window);
            }

            return true;
        }

        private static BilibiliUplinkTabWorker TryGetActiveTopWorker()
        {
            if (ActiveWorkerField == null || Find.WindowStack == null)
            {
                return null;
            }

            Window_UplinkResearch window = Find.WindowStack.WindowOfType<Window_UplinkResearch>();
            if (window == null || !Find.WindowStack.GetsInput(window))
            {
                return null;
            }

            return ActiveWorkerField.GetValue(window) as BilibiliUplinkTabWorker;
        }

        private static void OnAssembliesLoaded(IReadOnlyList<Assembly> assemblies)
        {
            LongEventHandler.ExecuteWhenFinished(delegate
            {
                try
                {
                    Install(modContentPack);
                }
                catch (Exception error)
                {
                    Log.Error("[Nivarian Bilibili Uplink] 上行链路分页重注册失败：" + error);
                }
            });
        }
    }

    public sealed class BilibiliUplinkTabWorker : UplinkTabWorker
    {
        private readonly BilibiliUplinkPanel panel = new BilibiliUplinkPanel();
        private UplinkTabHost host;
        private bool failed;

        public override void Bind(UplinkTabHost host)
        {
            this.host = host;
        }

        internal bool ActivateSelf()
        {
            if (host == null || Def == null)
            {
                return false;
            }

            host.Activate(Def);
            return true;
        }

        public override bool IsAvailable()
        {
            return BilibiliUplinkMod.Enabled;
        }

        public override void OnSelected()
        {
            panel.ResetDragState();
        }

        internal bool IsUrlFocused => panel.IsUrlFieldFocused;

        internal void SubmitUrlFromKeyboard()
        {
            panel.SubmitCurrentUrl();
        }

        public override void Draw(Rect content, UplinkTabDrawContext context)
        {
            if (!failed)
            {
                try
                {
                    panel.Draw(content, context);
                    return;
                }
                catch (Exception error)
                {
                    failed = true;
                    Log.Error("[Nivarian Bilibili Uplink] 分页绘制异常，已降级显示：" + error);
                }
            }

            Widgets.Label(content, "NBU_TabUnavailable".Translate());
        }
    }
}
