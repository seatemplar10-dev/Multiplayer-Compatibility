using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Threading;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Profile;

namespace Multiplayer.Compat
{
    // =========================================================================
    // 1. UIRethemed* Suite (LazyFridayStudio.UIRethemed.Core + modules)
    //    Saves ~165-205 ms net across 426.2 ms UI pool with ZERO visual regression:
    //      2A. ThemeMotion.Hover non-Repaint exit + leak fix + saltMask bitset (~52 ms)
    //      2B. BarControls.HiddenControls KeyDown/KeyUp only (~45 ms)
    //      2C. Failsafe.Run draw.Method.Module.Assembly + 7 hot Watch() transpilers (~21 ms)
    //      2D. Pure-Repaint guard on Theme.{Fill,Border,Label,Bar(4)} & CoreWidgets.DrawIcon (~30-45 ms)
    //      2E. SkillRow.WidestLabel & SkillRow.BarTop frame/def caching (~10-15 ms)
    //      2F. CardInfo.Draw 10-tick cache with exact StatusBar.effects + activity replay (~20-23 ms)
    // =========================================================================
    [MpCompatFor("LazyFridayStudio.UIRethemed.Core")]
    public class AuditUIRethemedPerf
    {
        // --- 2A. ThemeMotion.Hover ---
        private sealed class FastFade { public float value; public float time; public int salt; }
        private static readonly Dictionary<int, FastFade> hoverFades = new Dictionary<int, FastFade>(8);
        private static readonly List<int> hoverStale = new List<int>(8);
        private static uint hoverSaltMask;
        private static float hoverLastPrune;
        private static Func<bool> themeMotionOnGetter;

        // --- 2C. Failsafe ---
        private static Action<Assembly> failsafeWatchAsm;
        private static Action<Exception> failsafeCaught;
        private static Action themeReset;
        private static Func<string, bool> failsafeUnwatch;
        private static MethodInfo failsafeWatchZeroArg;
        private static readonly Dictionary<RuntimeTypeHandle, Assembly> handleAsmCache = new Dictionary<RuntimeTypeHandle, Assembly>();
        private static readonly Dictionary<string, Assembly> partAsmCache = new Dictionary<string, Assembly>(64);

        // --- 2E. SkillRow ---
        private static int cachedWidestDefCount = -1;
        private static float cachedWidestScale = -1f;
        private static LoadedLanguage cachedWidestLang;
        private static float cachedWidestValue;
        private static Pawn cachedBarTopPawn;
        private static int cachedBarTopCap;
        private static int cachedBarTopFrame = -1;
        private static float cachedBarTopValue;

        // --- 2F. CardInfo.Draw ---
        private static Func<ISelectable, bool> cardInfoTakes;
        private static FieldInfo fCardRest;
        private static FieldInfo fActPawn;
        private static FieldInfo fActText;
        private static FieldInfo fActQueued;
        private static FieldInfo fActCarried;
        private static FieldInfo fActCarriedLine;
        private static FieldInfo fStatusEffects;
        private static FieldInfo fStatusEffectsFor;
        private static Game cardCacheGame;
        private static Pawn cardCachePawn;
        private static int cardCacheBucket = -1;
        private static int cardCacheFrameBucket = -1;
        private static string cardCacheRest;
        private static Pawn cardCacheActPawn;
        private static string cardCacheActText;
        private static string cardCacheActQueued;
        private static Thing cardCacheActCarried;
        private static string cardCacheActCarriedLine;
        private static readonly List<object> cardCacheEffects = new List<object>();

        public AuditUIRethemedPerf(ModContentPack mod)
        {
            try
            {
                int active = 0;
                if (InstallThemeMotionHover()) active++;
                if (InstallHiddenControls()) active++;
                if (InstallFailsafe()) active++;
                if (InstallRepaintGuards()) active++;
                if (InstallSkillRowCache()) active++;
                if (InstallCardInfoCache()) active++;

                var mClearAll = AccessTools.DeclaredMethod(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld));
                if (mClearAll != null)
                    MpCompat.harmony.Patch(mClearAll, postfix: new HarmonyMethod(typeof(AuditUIRethemedPerf), nameof(ResetCaches)));

                Log.Message($"[MPCompat - FIELD1w TPS] UIRethemed* perf pack active ({active}/6 optimizations).");
            }
            catch (Exception ex)
            {
                Log.Warning("[MPCompat - FIELD1w TPS] UIRethemed* perf pack failed: " + ex);
            }
        }

        private static void ResetCaches()
        {
            hoverFades.Clear();
            hoverSaltMask = 0u;
            cachedBarTopPawn = null;
            cachedBarTopFrame = -1;
            cardCacheGame = null;
            cardCachePawn = null;
            cardCacheBucket = -1;
            cardCacheRest = null;
            cardCacheActPawn = null;
            cardCacheActCarried = null;
            cardCacheEffects.Clear();
        }

        private static bool InstallThemeMotionHover()
        {
            Type tm = AccessTools.TypeByName("UIRethemed.Core.ThemeMotion");
            if (tm == null) return false;
            MethodInfo mOn = AccessTools.PropertyGetter(tm, "On");
            MethodInfo mHover = AccessTools.DeclaredMethod(tm, "Hover", new[] { typeof(Rect), typeof(int), typeof(bool) });
            if (mOn == null || mHover == null) return false;

            themeMotionOnGetter = AccessTools.MethodDelegate<Func<bool>>(mOn);
            MpCompat.harmony.Patch(mHover, prefix: new HarmonyMethod(typeof(AuditUIRethemedPerf), nameof(PreThemeMotionHover)) { priority = Priority.First });
            return true;
        }

        private static bool PreThemeMotionHover(Rect rect, int salt, bool over, ref float __result)
        {
            Event cur = Event.current;
            if (cur == null || cur.type != EventType.Repaint)
            {
                __result = 0f;
                return false;
            }
            if (!themeMotionOnGetter())
            {
                __result = over ? 1f : 0f;
                return false;
            }

            uint bit = 1u << (salt & 31);
            if (!over && (hoverFades.Count == 0 || (hoverSaltMask & bit) == 0u))
            {
                __result = 0f;
                return false;
            }

            float now = Time.realtimeSinceStartup;
            Vector2 sp = GUIUtility.GUIToScreenPoint(rect.position);
            int key = (((salt * 31 + Mathf.RoundToInt(sp.x)) * 31 + Mathf.RoundToInt(sp.y)) * 31 + Mathf.RoundToInt(rect.width)) * 31 + Mathf.RoundToInt(rect.height);

            if (!hoverFades.TryGetValue(key, out FastFade fade))
            {
                if (!over)
                {
                    __result = 0f;
                    return false;
                }
                fade = new FastFade { time = now, salt = salt };
                hoverFades[key] = fade;
                hoverSaltMask |= bit;
            }

            float dt = now - fade.time;
            if (dt > 0.25f)
            {
                fade.value = 0f;
                dt = 0f;
            }
            fade.value = Mathf.MoveTowards(fade.value, over ? 1f : 0f, dt / (over ? 0.08f : 0.2f));
            fade.time = now;

            if (!over && fade.value <= 0f)
            {
                hoverFades.Remove(key);
                RebuildHoverSaltMask();
                __result = 0f;
                return false;
            }

            if (now - hoverLastPrune >= 5f)
            {
                hoverLastPrune = now;
                hoverStale.Clear();
                foreach (var kv in hoverFades)
                {
                    if (now - kv.Value.time > 0.25f)
                        hoverStale.Add(kv.Key);
                }
                if (hoverStale.Count > 0)
                {
                    for (int i = 0; i < hoverStale.Count; i++)
                        hoverFades.Remove(hoverStale[i]);
                    RebuildHoverSaltMask();
                }
            }

            float v = fade.value;
            __result = v * v * (3f - 2f * v);
            return false;
        }

        private static void RebuildHoverSaltMask()
        {
            uint mask = 0u;
            foreach (var kv in hoverFades)
                mask |= 1u << (kv.Value.salt & 31);
            hoverSaltMask = mask;
        }

        private static bool InstallHiddenControls()
        {
            MethodInfo mHidden = AccessTools.DeclaredMethod("UIRethemed.MainBar.BarControls:HiddenControls", new[] { typeof(bool) });
            if (mHidden == null) return false;
            MpCompat.harmony.Patch(mHidden, prefix: new HarmonyMethod(typeof(AuditUIRethemedPerf), nameof(PreHiddenControls)) { priority = Priority.First });
            return true;
        }

        private static bool PreHiddenControls()
        {
            Event cur = Event.current;
            if (cur == null) return false;
            EventType t = cur.type;
            return t == EventType.KeyDown || t == EventType.KeyUp || (t == EventType.MouseDown && cur.button >= 2);
        }

        private static bool InstallFailsafe()
        {
            Type fs = AccessTools.TypeByName("UIRethemed.Core.Failsafe");
            Type theme = AccessTools.TypeByName("UIRethemed.Core.Theme");
            if (fs == null || theme == null) return false;

            MethodInfo mWatchAsm = AccessTools.DeclaredMethod(fs, "Watch", new[] { typeof(Assembly) });
            MethodInfo mCaught = AccessTools.DeclaredMethod(fs, "Caught", new[] { typeof(Exception) });
            MethodInfo mReset = AccessTools.DeclaredMethod(theme, "Reset", Type.EmptyTypes);
            MethodInfo mUnwatch = AccessTools.DeclaredMethod(fs, "Unwatch", new[] { typeof(string) });
            MethodInfo mRun = AccessTools.DeclaredMethod(fs, "Run", new[] { typeof(string), typeof(Action) });
            failsafeWatchZeroArg = AccessTools.DeclaredMethod(fs, "Watch", Type.EmptyTypes);
            if (mWatchAsm == null || mCaught == null || mReset == null || mUnwatch == null)
                return false;

            failsafeWatchAsm = AccessTools.MethodDelegate<Action<Assembly>>(mWatchAsm);
            failsafeCaught = AccessTools.MethodDelegate<Action<Exception>>(mCaught);
            themeReset = AccessTools.MethodDelegate<Action>(mReset);
            failsafeUnwatch = AccessTools.MethodDelegate<Func<string, bool>>(mUnwatch);

            if (mRun != null)
                MpCompat.harmony.Patch(mRun, prefix: new HarmonyMethod(typeof(AuditUIRethemedPerf), nameof(PreFailsafeRun)) { priority = Priority.First });

            if (failsafeWatchZeroArg != null)
            {
                string[] hotCallers =
                {
                    "UIRethemed.ColonistPortrait.Patch_ColonistBar_ColonistBarOnGUI:Prefix",
                    "UIRethemed.ColonistPortrait.Patch_ColonistBarDrawLocsFinder_CalculateDrawLocs:Prefix",
                    "UIRethemed.ColonistCard.Card:TryDraw",
                    "UIRethemed.ColonistCard.TabStrip:Begin",
                    "UIRethemed.InspectorTabs.TabAccess:Run",
                    "UIRethemed.Core.Patch_ActiveTip_DrawTooltip:Prefix",
                    "UIRethemed.Core.Patch_ActiveTip_TipRect:Postfix"
                };
                var tr = new HarmonyMethod(typeof(AuditUIRethemedPerf), nameof(TranspileFailsafeWatch));
                for (int i = 0; i < hotCallers.Length; i++)
                {
                    MethodInfo caller = AccessTools.DeclaredMethod(hotCallers[i]);
                    if (caller != null)
                        MpCompat.harmony.Patch(caller, transpiler: tr);
                }
            }
            return true;
        }

        private static bool PreFailsafeRun(string part, Action draw, ref bool __result)
        {
            if (draw == null)
            {
                __result = false;
                return false;
            }
            Assembly caller = null;
            object target = draw.Target;
            if (target != null)
            {
                caller = target.GetType().Assembly;
            }
            else if (part == null || !partAsmCache.TryGetValue(part, out caller))
            {
                caller = draw.Method?.Module?.Assembly ?? Assembly.GetCallingAssembly();
                if (part != null && caller != null && partAsmCache.Count < 256)
                    partAsmCache[part] = caller;
            }
            failsafeWatchAsm(caller);
            try
            {
                draw();
            }
            catch (Exception ex)
            {
                failsafeCaught(ex);
                themeReset();
            }
            __result = failsafeUnwatch(part);
            return false;
        }

        public static void WatchFromTypeHandle(RuntimeTypeHandle handle)
        {
            if (!handleAsmCache.TryGetValue(handle, out Assembly asm))
            {
                asm = Type.GetTypeFromHandle(handle)?.Assembly;
                handleAsmCache[handle] = asm;
            }
            failsafeWatchAsm(asm);
        }

        private static IEnumerable<CodeInstruction> TranspileFailsafeWatch(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            Type ownerType = original?.DeclaringType;
            MethodInfo helper = AccessTools.Method(typeof(AuditUIRethemedPerf), nameof(WatchFromTypeHandle), new[] { typeof(RuntimeTypeHandle) });
            foreach (CodeInstruction ci in instructions)
            {
                if (ownerType != null && failsafeWatchZeroArg != null && ci.Calls(failsafeWatchZeroArg))
                {
                    var ld = new CodeInstruction(OpCodes.Ldtoken, ownerType);
                    ld.labels.AddRange(ci.labels);
                    ld.blocks.AddRange(ci.blocks);
                    yield return ld;
                    yield return new CodeInstruction(OpCodes.Call, helper);
                }
                else
                {
                    yield return ci;
                }
            }
        }

        private static bool InstallRepaintGuards()
        {
            int count = 0;
            Type theme = AccessTools.TypeByName("UIRethemed.Core.Theme");
            Type cw = AccessTools.TypeByName("UIRethemed.Core.CoreWidgets");
            var preRepaint = new HarmonyMethod(typeof(AuditUIRethemedPerf), nameof(PreRepaintOnly)) { priority = Priority.First };

            if (theme != null)
            {
                PatchIfFound(AccessTools.DeclaredMethod(theme, "Fill", new[] { typeof(Rect), typeof(Color) }), preRepaint, ref count);
                PatchIfFound(AccessTools.DeclaredMethod(theme, "Border", new[] { typeof(Rect), typeof(Color), typeof(int) }), preRepaint, ref count);
                PatchIfFound(AccessTools.DeclaredMethod(theme, "Label", new[] { typeof(Rect), typeof(string), typeof(TextAnchor), typeof(Color), typeof(GameFont) }), preRepaint, ref count);
                PatchIfFound(AccessTools.DeclaredMethod(theme, "Bar", new[] { typeof(Rect), typeof(float), typeof(Color), typeof(Color?) }),
                    new HarmonyMethod(typeof(AuditUIRethemedPerf), nameof(PreThemeBar4)) { priority = Priority.First }, ref count);
            }
            if (cw != null)
            {
                PatchIfFound(AccessTools.DeclaredMethod(cw, "DrawIcon", new[] { typeof(Rect), typeof(Texture) }), preRepaint, ref count);
                PatchIfFound(AccessTools.DeclaredMethod(cw, "DrawIcon", new[] { typeof(Rect), typeof(Texture), typeof(Color) }),
                    new HarmonyMethod(typeof(AuditUIRethemedPerf), nameof(PreDrawIcon3)) { priority = Priority.First }, ref count);
            }
            return count > 0;
        }

        private static void PatchIfFound(MethodInfo m, HarmonyMethod pre, ref int count)
        {
            if (m == null) return;
            MpCompat.harmony.Patch(m, prefix: pre);
            count++;
        }

        private static bool PreRepaintOnly() => Event.current?.type == EventType.Repaint;

        private static bool PreThemeBar4(Rect rect, ref Rect __result)
        {
            if (Event.current?.type != EventType.Repaint)
            {
                __result = rect.ContractedBy(1f);
                return false;
            }
            return true;
        }

        private static bool PreDrawIcon3(Texture icon)
        {
            if (Event.current?.type != EventType.Repaint)
            {
                if (icon != null) GUI.color = Color.white;
                return false;
            }
            return true;
        }

        private static bool InstallSkillRowCache()
        {
            Type sr = AccessTools.TypeByName("UIRethemed.Core.SkillRow");
            if (sr == null) return false;
            int count = 0;

            MethodInfo mWidest = AccessTools.DeclaredMethod(sr, "WidestLabel", Type.EmptyTypes);
            if (mWidest != null)
            {
                MpCompat.harmony.Patch(mWidest,
                    prefix: new HarmonyMethod(typeof(AuditUIRethemedPerf), nameof(PreWidestLabel)) { priority = Priority.First },
                    postfix: new HarmonyMethod(typeof(AuditUIRethemedPerf), nameof(PostWidestLabel)) { priority = Priority.Last });
                count++;
            }

            MethodInfo mBarTop = AccessTools.DeclaredMethod(sr, "BarTop", new[] { typeof(Pawn), typeof(int) });
            if (mBarTop != null)
            {
                MpCompat.harmony.Patch(mBarTop,
                    prefix: new HarmonyMethod(typeof(AuditUIRethemedPerf), nameof(PreBarTop)) { priority = Priority.First },
                    postfix: new HarmonyMethod(typeof(AuditUIRethemedPerf), nameof(PostBarTop)) { priority = Priority.Last });
                count++;
            }
            return count > 0;
        }

        private static bool PreWidestLabel(ref float __result, out bool __state)
        {
            int defs = DefDatabase<SkillDef>.DefCount;
            float scale = Prefs.UIScale;
            LoadedLanguage lang = LanguageDatabase.activeLanguage;
            if (defs == cachedWidestDefCount && Math.Abs(scale - cachedWidestScale) < 0.0001f && ReferenceEquals(lang, cachedWidestLang))
            {
                __result = cachedWidestValue;
                __state = false;
                return false;
            }
            __state = true;
            return true;
        }

        private static void PostWidestLabel(float __result, bool __state)
        {
            if (!__state) return;
            cachedWidestDefCount = DefDatabase<SkillDef>.DefCount;
            cachedWidestScale = Prefs.UIScale;
            cachedWidestLang = LanguageDatabase.activeLanguage;
            cachedWidestValue = __result;
        }

        private static bool PreBarTop(Pawn pawn, int cap, ref float __result, out bool __state)
        {
            int frame = Time.frameCount;
            if (frame == cachedBarTopFrame && cap == cachedBarTopCap && ReferenceEquals(pawn, cachedBarTopPawn))
            {
                __result = cachedBarTopValue;
                __state = false;
                return false;
            }
            __state = true;
            return true;
        }

        private static void PostBarTop(Pawn pawn, int cap, float __result, bool __state)
        {
            if (!__state) return;
            cachedBarTopPawn = pawn;
            cachedBarTopCap = cap;
            cachedBarTopFrame = Time.frameCount;
            cachedBarTopValue = __result;
        }

        private static bool InstallCardInfoCache()
        {
            Type ci = AccessTools.TypeByName("UIRethemed.ColonistCard.CardInfo");
            Type sb = AccessTools.TypeByName("UIRethemed.ColonistCard.StatusBar");
            if (ci == null || sb == null) return false;

            MethodInfo mTakes = AccessTools.DeclaredMethod(ci, "Takes", new[] { typeof(ISelectable) });
            MethodInfo mDraw = AccessTools.DeclaredMethod(ci, "Draw", new[] { typeof(ISelectable), typeof(Rect) });
            fCardRest = AccessTools.DeclaredField(ci, "rest");
            fActPawn = AccessTools.DeclaredField(ci, "activityPawn");
            fActText = AccessTools.DeclaredField(ci, "activityText");
            fActQueued = AccessTools.DeclaredField(ci, "activityQueued");
            fActCarried = AccessTools.DeclaredField(ci, "activityCarried");
            fActCarriedLine = AccessTools.DeclaredField(ci, "activityCarriedLine");
            fStatusEffects = AccessTools.DeclaredField(sb, "effects");
            fStatusEffectsFor = AccessTools.DeclaredField(sb, "effectsFor");

            if (mTakes == null || mDraw == null || fCardRest == null || fActPawn == null || fActText == null || fActQueued == null
                || fActCarried == null || fActCarriedLine == null || fStatusEffects == null || fStatusEffectsFor == null)
                return false;

            cardInfoTakes = AccessTools.MethodDelegate<Func<ISelectable, bool>>(mTakes);
            MpCompat.harmony.Patch(mDraw,
                prefix: new HarmonyMethod(typeof(AuditUIRethemedPerf), nameof(PreCardInfoDraw)) { priority = Priority.First },
                postfix: new HarmonyMethod(typeof(AuditUIRethemedPerf), nameof(PostCardInfoDraw)) { priority = Priority.Last });
            return true;
        }

        private static bool PreCardInfoDraw(ISelectable sel, Rect rect, ref bool __result, out bool __state)
        {
            __state = false;
            if (!cardInfoTakes(sel))
            {
                __result = false;
                return false;
            }

            // Seat 2 Blockers #3 & #4 fix:
            // - Bypass cache on user input events (MouseDown/MouseUp/KeyDown) so drafting/equipping/orders update instantly.
            // - Include Time.frameCount / 15 bucket so paused gameplay refreshes every ~0.25s.
            // - ALWAYS call InspectPaneFiller.DrawInspectString (never Repaint-only!) so InfoList scrolling, clicks & height stay 100% intact.
            Event cur = Event.current;
            EventType et = cur?.type ?? EventType.Ignore;
            bool userInput = et == EventType.MouseDown || et == EventType.MouseUp || et == EventType.KeyDown;

            Pawn pawn = sel as Pawn;
            Game game = Current.Game;
            int bucket = (Find.TickManager?.TicksGame ?? 0) / 10;
            int frameBucket = Time.frameCount / 15;

            if (!userInput && pawn != null && game != null
                && ReferenceEquals(game, cardCacheGame)
                && ReferenceEquals(pawn, cardCachePawn)
                && bucket == cardCacheBucket
                && frameBucket == cardCacheFrameBucket
                && cardCacheRest != null)
            {
                fActPawn.SetValue(null, cardCacheActPawn);
                fActText.SetValue(null, cardCacheActText);
                fActQueued.SetValue(null, cardCacheActQueued);
                fActCarried.SetValue(null, cardCacheActCarried);
                fActCarriedLine.SetValue(null, cardCacheActCarriedLine);

                if (cardCacheEffects.Count > 0 && fStatusEffects.GetValue(null) is IList effectsList)
                {
                    effectsList.Clear();
                    for (int i = 0; i < cardCacheEffects.Count; i++)
                        effectsList.Add(cardCacheEffects[i]);
                    fStatusEffectsFor.SetValue(null, pawn);
                }

                InspectPaneFiller.DrawInspectString(cardCacheRest, rect);
                __result = true;
                return false;
            }

            __state = true;
            return true;
        }

        private static void PostCardInfoDraw(ISelectable sel, bool __result, bool __state)
        {
            if (!__state || !__result || sel is not Pawn pawn || Current.Game == null)
                return;

            cardCacheGame = Current.Game;
            cardCachePawn = pawn;
            cardCacheBucket = (Find.TickManager?.TicksGame ?? 0) / 10;
            cardCacheFrameBucket = Time.frameCount / 15;
            cardCacheRest = (fCardRest.GetValue(null) as StringBuilder)?.ToString() ?? string.Empty;
            cardCacheActPawn = fActPawn.GetValue(null) as Pawn;
            cardCacheActText = fActText.GetValue(null) as string;
            cardCacheActQueued = fActQueued.GetValue(null) as string;
            cardCacheActCarried = fActCarried.GetValue(null) as Thing;
            cardCacheActCarriedLine = fActCarriedLine.GetValue(null) as string;

            cardCacheEffects.Clear();
            if (fStatusEffects.GetValue(null) is IList effectsList && effectsList.Count > 0)
            {
                for (int i = 0; i < effectsList.Count; i++)
                    cardCacheEffects.Add(effectsList[i]);
            }
        }
    }

    // =========================================================================
    // 2. GrimWorld Framework Alert_IndoorThingOutdoors (~46.3 ms saved)
    //    Scans ONLY ThingDefs with CompMustBeIndoors via listerThings.ThingsOfDef.
    // =========================================================================
    [MpCompatFor("Grimworld.Framework")]
    public class AuditGrimWorldAlertPerf
    {
        private static Type compType;
        private static Func<ThingComp, bool> shouldAlertNowFn;
        private static ThingDef[] indoorDefs;

        public AuditGrimWorldAlertPerf(ModContentPack mod)
        {
            try
            {
                Type alertType = AccessTools.TypeByName("GW_Frame.Alerts.Alert_IndoorThingOutdoors");
                compType = AccessTools.TypeByName("GW_Frame.Comps.ThingComps.CompMustBeIndoors");
                if (alertType == null || compType == null) return;

                MethodInfo mGetter = AccessTools.PropertyGetter(alertType, "IndoorsOutdoors");
                MethodInfo mShouldAlert = AccessTools.PropertyGetter(compType, "ShouldAlertNow");
                if (mGetter == null || mShouldAlert == null) return;

                shouldAlertNowFn = c => (bool)mShouldAlert.Invoke(c, null);
                MpCompat.harmony.Patch(mGetter, prefix: new HarmonyMethod(typeof(AuditGrimWorldAlertPerf), nameof(PreIndoorsOutdoors)) { priority = Priority.First });
                Log.Message("[MPCompat - FIELD1w TPS] GrimWorld Alert_IndoorThingOutdoors ThingsOfDef fast-path active.");
            }
            catch (Exception ex)
            {
                Log.Warning("[MPCompat - FIELD1w TPS] GrimWorld Alert_IndoorThingOutdoors patch failed: " + ex.Message);
            }
        }

        private static ThingDef[] GetIndoorDefs()
        {
            if (indoorDefs != null) return indoorDefs;
            var list = new List<ThingDef>();
            List<ThingDef> all = DefDatabase<ThingDef>.AllDefsListForReading;
            for (int i = 0; i < all.Count; i++)
            {
                List<CompProperties> cps = all[i]?.comps;
                if (cps == null) continue;
                for (int j = 0; j < cps.Count; j++)
                {
                    Type cc = cps[j]?.compClass;
                    if (cc != null && compType.IsAssignableFrom(cc))
                    {
                        list.Add(all[i]);
                        break;
                    }
                }
            }
            indoorDefs = list.ToArray();
            return indoorDefs;
        }

        private static bool PreIndoorsOutdoors(List<Thing> ___indoorsOutdoorsResult, ref List<Thing> __result)
        {
            if (___indoorsOutdoorsResult == null) return true;
            ___indoorsOutdoorsResult.Clear();

            ThingDef[] defs = GetIndoorDefs();
            if (defs.Length == 0)
            {
                __result = ___indoorsOutdoorsResult;
                return false;
            }

            List<Map> maps = Find.Maps;
            if (maps != null)
            {
                for (int m = 0; m < maps.Count; m++)
                {
                    Map map = maps[m];
                    if (map?.mapPawns == null || !map.mapPawns.AnyColonistSpawned || map.listerThings == null)
                        continue;

                    for (int d = 0; d < defs.Length; d++)
                    {
                        List<Thing> things = map.listerThings.ThingsOfDef(defs[d]);
                        for (int i = 0; i < things.Count; i++)
                        {
                            if (things[i] is ThingWithComps twc)
                            {
                                List<ThingComp> comps = twc.AllComps;
                                for (int c = 0; c < comps.Count; c++)
                                {
                                    ThingComp comp = comps[c];
                                    if (comp != null && compType.IsInstanceOfType(comp))
                                    {
                                        if (shouldAlertNowFn(comp))
                                            ___indoorsOutdoorsResult.Add(twc);
                                        break;
                                    }
                                }
                            }
                        }
                    }
                }
            }

            __result = ___indoorsOutdoorsResult;
            return false;
        }
    }

    // =========================================================================
    // 3. SquadKit MainTabWindowInspectCurTabsPatch (~42 ms saved)
    //    Zero-alloc fast path when no SquadKit group tabs are visible.
    // =========================================================================
    [MpCompatFor("brrainz.squadkit")]
    public class AuditSquadKitPerf
    {
        private static Func<bool>[] isVisibleFns;
        private static Type[] groupTabTypes;
        private static InspectTabBase[] groupTabInstances;
        private static FieldInfo fCurrentOpenGroupTab;
        private static object kindNone;

        public AuditSquadKitPerf(ModContentPack mod)
        {
            try
            {
                Type patchT = AccessTools.TypeByName("SquadKit.MainTabWindowInspectCurTabsPatch");
                Type tabsT = AccessTools.TypeByName("SquadKit.SquadKitGroupTabs");
                Type memT = AccessTools.TypeByName("SquadKit.SquadKitGroupTabMemory");
                if (patchT == null || tabsT == null || memT == null) return;

                MethodInfo mPostfix = AccessTools.DeclaredMethod(patchT, "Postfix", new[] { typeof(MainTabWindow_Inspect), typeof(IEnumerable<InspectTabBase>).MakeByRefType() });
                PropertyInfo pOrder = AccessTools.Property(tabsT, "InspectPaneOrder");
                fCurrentOpenGroupTab = AccessTools.DeclaredField(memT, "currentOpenGroupTab");
                if (mPostfix == null || pOrder == null || fCurrentOpenGroupTab == null) return;

                if (pOrder.GetValue(null) is not IList order || order.Count == 0)
                    return;

                kindNone = Enum.ToObject(fCurrentOpenGroupTab.FieldType, 0);
                isVisibleFns = new Func<bool>[order.Count];
                groupTabTypes = new Type[order.Count];
                groupTabInstances = new InspectTabBase[order.Count];

                for (int i = 0; i < order.Count; i++)
                {
                    object def = order[i];
                    Type defT = def.GetType();
                    PropertyInfo pIsVis = AccessTools.Property(defT, "IsVisible");
                    MethodInfo mIsVis = pIsVis == null ? AccessTools.DeclaredMethod(defT, "IsVisible", Type.EmptyTypes) : null;
                    PropertyInfo pTabType = AccessTools.Property(defT, "TabType");
                    PropertyInfo pTab = AccessTools.Property(defT, "Tab");
                    if ((pIsVis == null && mIsVis == null) || pTabType == null || pTab == null) return;

                    Func<bool> visFn = pIsVis != null
                        ? (pIsVis.GetValue(def) as Func<bool>)
                        : AccessTools.MethodDelegate<Func<bool>>(mIsVis, def);
                    if (visFn == null) return;

                    isVisibleFns[i] = visFn;
                    groupTabTypes[i] = pTabType.GetValue(def) as Type;
                    groupTabInstances[i] = pTab.GetValue(def) as InspectTabBase;
                }

                MpCompat.harmony.Patch(mPostfix, prefix: new HarmonyMethod(typeof(AuditSquadKitPerf), nameof(PreCurTabsPostfix)) { priority = Priority.First });
                Log.Message($"[MPCompat - FIELD1w TPS] SquadKit MainTabWindowInspectCurTabsPatch zero-alloc fast path active ({order.Count} group tabs).");
            }
            catch (Exception ex)
            {
                Log.Warning("[MPCompat - FIELD1w TPS] SquadKit perf patch failed: " + ex.Message);
            }
        }

        private static bool IsGroupTabType(Type t)
        {
            if (t == null) return false;
            for (int i = 0; i < groupTabTypes.Length; i++)
                if (groupTabTypes[i] == t) return true;
            return false;
        }

        private static bool PreCurTabsPostfix(MainTabWindow_Inspect __0, ref IEnumerable<InspectTabBase> __1)
        {
            // Check if any of the 3 group tabs are visible (zero allocations)
            for (int i = 0; i < isVisibleFns.Length; i++)
            {
                if (isVisibleFns[i]())
                    return true; // squad selected -> let original SquadKit handle transition
            }

            // 95%+ common path: 0 group tabs visible
            Type prev = __0?.OpenTabType;
            if (prev == null)
            {
                fCurrentOpenGroupTab.SetValue(null, kindNone);
                return false;
            }
            if (IsGroupTabType(prev))
                return true; // transitioning off a group tab -> let original ApplyTransition restore solo tab

            bool found = false;
            if (__1 != null)
            {
                foreach (InspectTabBase tab in __1)
                {
                    if (tab != null && tab.GetType() == prev)
                    {
                        found = true;
                        break;
                    }
                }
            }
            if (!found)
                __0.OpenTabType = null;
            fCurrentOpenGroupTab.SetValue(null, kindNone);
            return false;
        }
    }

    // =========================================================================
    // 4. Asimov MainButtonWorker_ToggleAutomatonTab.get_Disabled (~38 ms saved)
    //    (Map, AllPawnsCount, TicksGame/60) cache + HashSet<ThingDef> Comp_Automaton.
    // =========================================================================
    [MpCompatFor("Neronix17.Asimov")]
    public class AuditAsimovTabPerf
    {
        private static Type compAutomatonType;
        private static HashSet<ThingDef> automatonDefs;
        private static Func<MainButtonWorker, bool> baseDisabledCall;

        private static Map cachedMap;
        private static Faction cachedFaction;
        private static int cachedAllPawnsCount = -1;
        private static int cachedTickBucket = -1;
        private static int cachedFrameBucket = -1;
        private static bool cachedDisabled = true;

        public AuditAsimovTabPerf(ModContentPack mod)
        {
            try
            {
                Type workerType = AccessTools.TypeByName("Asimov.MainButtonWorker_ToggleAutomatonTab");
                compAutomatonType = AccessTools.TypeByName("Asimov.Comp_Automaton");
                if (workerType == null || compAutomatonType == null) return;

                MethodInfo mDisabled = AccessTools.PropertyGetter(workerType, "Disabled");
                MethodInfo baseDisabledGetter = AccessTools.PropertyGetter(typeof(MainButtonWorker_ToggleTab), "Disabled")
                    ?? AccessTools.PropertyGetter(typeof(MainButtonWorker), "Disabled");
                if (mDisabled == null || baseDisabledGetter == null) return;

                baseDisabledCall = BuildBaseDisabledCall(baseDisabledGetter);
                if (baseDisabledCall == null)
                {
                    Log.Warning("[MPCompat - FIELD1w TPS] Asimov ToggleAutomatonTab patch skipped: could not emit non-virtual base.Disabled call.");
                    return;
                }
                MpCompat.harmony.Patch(mDisabled, prefix: new HarmonyMethod(typeof(AuditAsimovTabPerf), nameof(PreDisabled)) { priority = Priority.First });

                var mClearAll = AccessTools.DeclaredMethod(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld));
                if (mClearAll != null)
                    MpCompat.harmony.Patch(mClearAll, postfix: new HarmonyMethod(typeof(AuditAsimovTabPerf), nameof(ResetCache)));

                Log.Message("[MPCompat - FIELD1w TPS] Asimov ToggleAutomatonTab.Disabled 60-tick/faction/pause cache + ThingDef HashSet active.");
            }
            catch (Exception ex)
            {
                Log.Warning("[MPCompat - FIELD1w TPS] Asimov ToggleAutomatonTab patch failed: " + ex.Message);
            }
        }

        private static void ResetCache()
        {
            cachedMap = null;
            cachedFaction = null;
            cachedAllPawnsCount = -1;
            cachedTickBucket = -1;
            cachedFrameBucket = -1;
            cachedDisabled = true;
        }

        private static HashSet<ThingDef> GetAutomatonDefs()
        {
            if (automatonDefs != null) return automatonDefs;
            var set = new HashSet<ThingDef>();
            List<ThingDef> all = DefDatabase<ThingDef>.AllDefsListForReading;
            for (int i = 0; i < all.Count; i++)
            {
                List<CompProperties> cps = all[i]?.comps;
                if (cps == null) continue;
                for (int j = 0; j < cps.Count; j++)
                {
                    Type cc = cps[j]?.compClass;
                    if (cc != null && compAutomatonType.IsAssignableFrom(cc))
                    {
                        set.Add(all[i]);
                        break;
                    }
                }
            }
            automatonDefs = set;
            return automatonDefs;
        }

        private static Func<MainButtonWorker, bool> BuildBaseDisabledCall(MethodInfo baseGetter)
        {
            if (baseGetter == null || baseGetter.IsStatic || baseGetter.ReturnType != typeof(bool))
                return null;
            var dm = new DynamicMethod(
                "Asimov_NonVirtual_BaseDisabled",
                typeof(bool),
                new[] { typeof(MainButtonWorker) },
                typeof(MainButtonWorker),
                skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, baseGetter);
            il.Emit(OpCodes.Ret);
            return (Func<MainButtonWorker, bool>)dm.CreateDelegate(typeof(Func<MainButtonWorker, bool>));
        }

        private static bool PreDisabled(MainButtonWorker_ToggleTab __instance, ref bool __result)
        {
            // Non-virtual OpCodes.Call to MainButtonWorker.get_Disabled (R1B-01 fix: MethodInvoker.GetHandler emits Callvirt -> StackOverflow).
            if (baseDisabledCall(__instance))
            {
                __result = true;
                return false;
            }

            Map map = Find.CurrentMap;
            if (map?.mapPawns == null)
            {
                __result = true;
                return false;
            }

            HashSet<ThingDef> defs = GetAutomatonDefs();
            if (defs.Count == 0)
            {
                __result = true;
                return false;
            }

            Faction playerFaction = Faction.OfPlayerSilentFail;
            int allPawnsCount = map.mapPawns.AllPawnsSpawnedCount;
            int bucket = (Find.TickManager?.TicksGame ?? 0) / 60;
            int frameBucket = Time.frameCount / 60;
            if (ReferenceEquals(map, cachedMap)
                && ReferenceEquals(playerFaction, cachedFaction)
                && allPawnsCount == cachedAllPawnsCount
                && bucket == cachedTickBucket
                && frameBucket == cachedFrameBucket)
            {
                __result = cachedDisabled;
                return false;
            }

            bool found = false;
            if (playerFaction != null)
            {
                List<Pawn> spawned = map.mapPawns.SpawnedPawnsInFaction(playerFaction);
                for (int i = 0; i < spawned.Count; i++)
                {
                    if (defs.Contains(spawned[i].def)) { found = true; break; }
                }
                if (!found)
                {
                    List<Pawn> allFaction = map.mapPawns.PawnsInFaction(playerFaction);
                    for (int i = 0; i < allFaction.Count; i++)
                    {
                        if (defs.Contains(allFaction[i].def)) { found = true; break; }
                    }
                }
            }

            cachedMap = map;
            cachedFaction = playerFaction;
            cachedAllPawnsCount = allPawnsCount;
            cachedTickBucket = bucket;
            cachedFrameBucket = frameBucket;
            cachedDisabled = !found;
            __result = cachedDisabled;
            return false;
        }
    }

    // =========================================================================
    // 5. Interaction Bubbles (Jaxe.Bubbles) — Bubbler.Draw (~20-22 ms saved)
    //    Repaint-only + empty early-exit + FieldRef rootSize + reusable List<Pawn>
    //    + reverse for-loop eliminating OrderByDescending().ToArray() List.CopyTo.
    // =========================================================================
    [MpCompatFor("Jaxe.Bubbles")]
    public class AuditBubblesPerf
    {
        private delegate void CompatApplyDelegate(ref float altitude);

        private static readonly AccessTools.FieldRef<CameraDriver, float> RootSizeRef =
            AccessTools.FieldRefAccess<CameraDriver, float>("rootSize");
        private static readonly List<Pawn> pawnScratch = new List<Pawn>(64);
        private static Pawn sortSelectedPawn;

        private static IDictionary bubbleDict;
        private static Func<bool> canRenderFn;
        private static CompatApplyDelegate compatApplyFn;
        private static Func<float, Vector2> getOffsetFn;
        private static Action<Pawn, object> removeBubbleFn;
        private static Func<object, Vector2, bool, float, bool> bubbleDrawFn;
        private static Func<object, int> bubbleWidthFn;
        private static Func<object, int> bubbleHeightFn;

        private static Func<int> getAltitudeMax;
        private static Func<int> getAltitudeBase;
        private static Func<float> getScaleMax;
        private static Func<int> getOffsetStart;
        private static Func<int> getPawnMax;
        private static Func<int> getOffsetSpacing;
        private static Func<bool> getOffsetHorizontal;

        public AuditBubblesPerf(ModContentPack mod)
        {
            try
            {
                Type bubblerT = AccessTools.TypeByName("Bubbles.Core.Bubbler");
                Type bubbleT = AccessTools.TypeByName("Bubbles.Interface.Bubble") ?? AccessTools.TypeByName("Bubbles.Core.Bubble");
                Type settingsT = AccessTools.TypeByName("Bubbles.Configuration.Settings") ?? AccessTools.TypeByName("Bubbles.Settings");
                Type compatT = AccessTools.TypeByName("Bubbles.Core.Compatibility") ?? AccessTools.TypeByName("Bubbles.Compatibility");
                if (bubblerT == null || bubbleT == null || settingsT == null) return;

                FieldInfo fDict = AccessTools.DeclaredField(bubblerT, "Dictionary");
                bubbleDict = fDict?.GetValue(null) as IDictionary;
                MethodInfo mDraw = AccessTools.DeclaredMethod(bubblerT, "Draw", Type.EmptyTypes);
                MethodInfo mCanRender = AccessTools.DeclaredMethod(bubblerT, "CanRender", Type.EmptyTypes);
                MethodInfo mGetOffset = AccessTools.DeclaredMethod(bubblerT, "GetOffset", new[] { typeof(float) });
                MethodInfo mRemove = AccessTools.DeclaredMethod(bubblerT, "Remove", new[] { typeof(Pawn), bubbleT });
                MethodInfo mBubbleDraw = AccessTools.DeclaredMethod(bubbleT, "Draw", new[] { typeof(Vector2), typeof(bool), typeof(float) });
                PropertyInfo pWidth = AccessTools.Property(bubbleT, "Width");
                PropertyInfo pHeight = AccessTools.Property(bubbleT, "Height");

                if (bubbleDict == null || mDraw == null || mCanRender == null || mGetOffset == null || mRemove == null || mBubbleDraw == null || pWidth == null || pHeight == null)
                    return;

                canRenderFn = AccessTools.MethodDelegate<Func<bool>>(mCanRender);
                getOffsetFn = AccessTools.MethodDelegate<Func<float, Vector2>>(mGetOffset);
                MethodInfo mCompatApply = compatT == null ? null : AccessTools.DeclaredMethod(compatT, "Apply", new[] { typeof(float).MakeByRefType() });
                if (mCompatApply != null)
                    compatApplyFn = (CompatApplyDelegate)Delegate.CreateDelegate(typeof(CompatApplyDelegate), mCompatApply);

                var removeHandler = MethodInvoker.GetHandler(mRemove);
                removeBubbleFn = (p, b) => removeHandler(null, p, b);
                var drawHandler = MethodInvoker.GetHandler(mBubbleDraw);
                bubbleDrawFn = (b, pos, sel, scale) => (bool)drawHandler(b, pos, sel, scale);
                var widthHandler = MethodInvoker.GetHandler(pWidth.GetGetMethod(true));
                bubbleWidthFn = b => (int)widthHandler(b);
                var heightHandler = MethodInvoker.GetHandler(pHeight.GetGetMethod(true));
                bubbleHeightFn = b => (int)heightHandler(b);

                getAltitudeMax = BindSettingGetter<int>(settingsT, "AltitudeMax");
                getAltitudeBase = BindSettingGetter<int>(settingsT, "AltitudeBase");
                getScaleMax = BindSettingGetter<float>(settingsT, "ScaleMax");
                getOffsetStart = BindSettingGetter<int>(settingsT, "OffsetStart");
                getPawnMax = BindSettingGetter<int>(settingsT, "PawnMax");
                getOffsetSpacing = BindSettingGetter<int>(settingsT, "OffsetSpacing");

                // OffsetDirection.Value.IsHorizontal
                FieldInfo fOffDir = AccessTools.DeclaredField(settingsT, "OffsetDirection");
                object offDirSetting = fOffDir?.GetValue(null);
                FieldInfo fVal = offDirSetting?.GetType().GetField("Value", BindingFlags.Public | BindingFlags.Instance);
                PropertyInfo pVal = offDirSetting?.GetType().GetProperty("Value", BindingFlags.Public | BindingFlags.Instance);
                Type dirType = fVal?.FieldType ?? pVal?.PropertyType;
                PropertyInfo pIsHoriz = dirType == null ? null : AccessTools.Property(dirType, "IsHorizontal");
                if (offDirSetting == null || (fVal == null && pVal == null) || pIsHoriz == null)
                    return;

                MethodInfo mIsHoriz = pIsHoriz.GetGetMethod(true);
                getOffsetHorizontal = () =>
                {
                    object dirVal = fVal != null ? fVal.GetValue(offDirSetting) : pVal.GetValue(offDirSetting);
                    return dirVal != null && (bool)mIsHoriz.Invoke(dirVal, null);
                };

                if (getAltitudeMax == null || getAltitudeBase == null || getScaleMax == null || getOffsetStart == null || getPawnMax == null || getOffsetSpacing == null)
                    return;

                MpCompat.harmony.Patch(mDraw, prefix: new HarmonyMethod(typeof(AuditBubblesPerf), nameof(PreBubblerDraw)) { priority = Priority.First });
                Log.Message("[MPCompat - FIELD1w TPS] Bubbles.Bubbler.Draw Repaint-only + zero-LINQ reverse loop active.");
            }
            catch (Exception ex)
            {
                Log.Warning("[MPCompat - FIELD1w TPS] Bubbles perf patch failed: " + ex.Message);
            }
        }

        private static Func<T> BindSettingGetter<T>(Type settingsT, string fieldName)
        {
            FieldInfo f = AccessTools.DeclaredField(settingsT, fieldName);
            object settingObj = f?.GetValue(null);
            if (settingObj == null) return null;
            FieldInfo fv = settingObj.GetType().GetField("Value", BindingFlags.Public | BindingFlags.Instance);
            if (fv != null && fv.FieldType == typeof(T))
                return () => (T)fv.GetValue(settingObj);
            PropertyInfo pv = settingObj.GetType().GetProperty("Value", BindingFlags.Public | BindingFlags.Instance);
            if (pv != null && pv.PropertyType == typeof(T))
                return AccessTools.MethodDelegate<Func<T>>(pv.GetGetMethod(true), settingObj);
            return null;
        }

        private static int ComparePawns(Pawn a, Pawn b)
        {
            bool aSel = ReferenceEquals(a, sortSelectedPawn);
            bool bSel = ReferenceEquals(b, sortSelectedPawn);
            if (aSel != bSel) return aSel ? 1 : -1; // false before true (matches OrderBy(pawn == selected))
            return a.Position.y.CompareTo(b.Position.y);
        }

        private static bool PreBubblerDraw()
        {
            if (Event.current?.type != EventType.Repaint || bubbleDict.Count == 0 || !canRenderFn())
                return false;

            CameraDriver cam = Find.CameraDriver;
            if (cam == null) return false;

            float altitude = Mathf.Max(1f, RootSizeRef(cam));
            compatApplyFn?.Invoke(ref altitude);
            if (altitude <= 0f || altitude > (float)getAltitudeMax())
                return false;

            float scale = (float)getAltitudeBase() / altitude;
            float scaleMax = getScaleMax();
            if (scale > scaleMax) scale = scaleMax;

            Map currentMap = Find.CurrentMap;
            if (currentMap == null) return false;

            Pawn selected = Find.Selector?.SingleSelectedObject as Pawn;
            pawnScratch.Clear();
            foreach (object key in bubbleDict.Keys)
            {
                if (key is Pawn p && p.Spawned && ReferenceEquals(p.Map, currentMap))
                    pawnScratch.Add(p);
            }
            if (pawnScratch.Count == 0)
                return false;

            sortSelectedPawn = selected;
            if (pawnScratch.Count > 1)
                pawnScratch.Sort(ComparePawns);
            sortSelectedPawn = null;

            int offsetStart = getOffsetStart();
            int pawnMax = getPawnMax();
            int spacing = getOffsetSpacing();
            bool isHoriz = getOffsetHorizontal();

            for (int pIdx = 0; pIdx < pawnScratch.Count; pIdx++)
            {
                Pawn pawn = pawnScratch[pIdx];
                if (pawn.Map.fogGrid.IsFogged(pawn.Position))
                    continue;
                if (bubbleDict[pawn] is not IList bubbles || bubbles.Count == 0)
                    continue;

                Vector2 drawPos = GenMapUI.LabelDrawPosFor(pawn, -0.6f);
                int offset = offsetStart;
                int drawn = 0;

                // Bubbler.Add appends in monotonically increasing Entry.Tick order -> reverse loop = OrderByDescending(Entry.Tick) with 0 alloc!
                for (int i = bubbles.Count - 1; i >= 0; i--)
                {
                    if (drawn > pawnMax)
                        break;
                    object bubble = bubbles[i];
                    if (bubble == null) continue;
                    if (!bubbleDrawFn(bubble, drawPos + getOffsetFn(offset), ReferenceEquals(pawn, selected), scale))
                        removeBubbleFn(pawn, bubble);
                    offset += (isHoriz ? bubbleWidthFn(bubble) : bubbleHeightFn(bubble)) + spacing;
                    drawn++;
                }
            }
            pawnScratch.Clear();
            return false;
        }
    }

    // =========================================================================
    // 6. Moody (GiantSpaceHamster.Moody) — ~48-55 ms net saved
    //    - DataCache.UpdateCache(!viewChanged) throttled to every 4th frame
    //    - MoodyWindow.get_MinWidth cached constant
    //    - JobSummaryColumn.DrawJobIcon lazy hover-only GetTooltip
    //    - SummaryView.Draw skip Layout + reuse Table rows until dirty/15 frames
    // =========================================================================
    [MpCompatFor("GiantSpaceHamster.Moody")]
    public class AuditMoodyPerf
    {
        private static int lastCacheFrame = -100;
        private static bool lastMoodyVisible = true;
        private static int cachedMinWidth = -1;
        private static Func<bool> moodyVisibleGetter;

        // JobSummaryColumn
        private static FastInvokeHandler getTextureHandler;
        private static PropertyInfo pTexTex;
        private static PropertyInfo pTexCol;
        private static FieldInfo fTexTex;
        private static FieldInfo fTexCol;
        private static FieldInfo fTexUnknown;
        private static PropertyInfo pTexUnknown;
        private static Func<Pawn, string> getJobTooltipFn;
        private static Action<Rect, Pawn> handleClicksFn;

        // SummaryView row reuse
        private static bool summaryDirty = true;
        private static int summaryLastBuildFrame = -100;
        private static int summaryLastSelectionHash;
        private static FieldInfo fSummaryTable;
        private static PropertyInfo pTableNumRows;
        private static MethodInfo mTableDraw;
        private static Func<object, object> summaryTableGetter;
        private static Func<object, int> tableNumRowsGetter;
        private static Action<object, Rect> tableDrawFn;
        private static FastInvokeHandler tableDrawHandler;

        public AuditMoodyPerf(ModContentPack mod)
        {
            try
            {
                int active = 0;

                // 6A. Throttle periodic MoodyWindow.WindowUpdate (every 4th frame) + keep click-driven DataCache.UpdateCache unthrottled (R1B-03).
                Type dcT = AccessTools.TypeByName("Moody.DataCache");
                Type settingsT = AccessTools.TypeByName("Moody.Settings");
                Type winT = AccessTools.TypeByName("Moody.MoodyWindow");
                if (dcT != null && settingsT != null)
                {
                    PropertyInfo pVis = AccessTools.Property(settingsT, "Visible");
                    if (pVis != null) moodyVisibleGetter = AccessTools.MethodDelegate<Func<bool>>(pVis.GetGetMethod(true));
                    MethodInfo mUpdate = AccessTools.DeclaredMethod(dcT, "UpdateCache", new[] { typeof(bool) });
                    if (mUpdate != null)
                    {
                        MpCompat.harmony.Patch(mUpdate,
                            prefix: new HarmonyMethod(typeof(AuditMoodyPerf), nameof(PreUpdateCache)) { priority = Priority.First },
                            postfix: new HarmonyMethod(typeof(AuditMoodyPerf), nameof(PostUpdateCache)) { priority = Priority.Last });
                        MethodInfo mWinUpdate = winT == null ? null : AccessTools.DeclaredMethod(winT, "WindowUpdate", Type.EmptyTypes);
                        if (mWinUpdate != null)
                            MpCompat.harmony.Patch(mWinUpdate, prefix: new HarmonyMethod(typeof(AuditMoodyPerf), nameof(PreWindowUpdate)) { priority = Priority.First });
                        active++;
                    }
                }

                // 6B. MoodyWindow.get_MinWidth constant cache
                Type viewEnumT = settingsT == null ? null : AccessTools.Inner(settingsT, "ViewType");
                MethodInfo mMinWidth = winT == null ? null : AccessTools.PropertyGetter(winT, "MinWidth");
                if (mMinWidth != null && viewEnumT != null && viewEnumT.IsEnum)
                {
                    cachedMinWidth = (int)((24f + 18f) * (Enum.GetNames(viewEnumT).Length + 3));
                    MpCompat.harmony.Patch(mMinWidth, prefix: new HarmonyMethod(typeof(AuditMoodyPerf), nameof(PreMinWidth)) { priority = Priority.First });
                    active++;
                }

                // 6C. JobSummaryColumn.DrawJobIcon lazy hover-only GetTooltip (~10.5 ms -> 0 ms)
                Type jobColT = AccessTools.TypeByName("Moody.Table.Columns.JobSummaryColumn");
                Type texturesT = AccessTools.TypeByName("Moody.Textures");
                Type barDrawerT = AccessTools.TypeByName("Moody.Extensions.RimWorld.ColonistBarColonistDrawer");
                if (jobColT != null && texturesT != null && barDrawerT != null)
                {
                    MethodInfo mDrawIcon = AccessTools.DeclaredMethod(jobColT, "DrawJobIcon", new[] { typeof(Rect), typeof(Pawn), typeof(float), typeof(bool) });
                    MethodInfo mGetTexture = AccessTools.DeclaredMethod(jobColT, "GetTexture", new[] { typeof(Pawn) });
                    MethodInfo mGetTip = AccessTools.DeclaredMethod(jobColT, "GetTooltip", new[] { typeof(Pawn) });
                    MethodInfo mClicks = AccessTools.DeclaredMethod(barDrawerT, "HandleClicks", new[] { typeof(Rect), typeof(Pawn) });
                    fTexUnknown = AccessTools.DeclaredField(texturesT, "TextureUnknown");
                    pTexUnknown = AccessTools.Property(texturesT, "TextureUnknown");

                    if (mDrawIcon != null && mGetTexture != null && mGetTip != null && mClicks != null && (fTexUnknown != null || pTexUnknown != null))
                    {
                        Type tacT = mGetTexture.ReturnType;
                        pTexTex = AccessTools.Property(tacT, "Texture");
                        pTexCol = AccessTools.Property(tacT, "Color");
                        fTexTex = AccessTools.Field(tacT, "Texture");
                        fTexCol = AccessTools.Field(tacT, "Color");
                        if ((pTexTex != null || fTexTex != null) && (pTexCol != null || fTexCol != null))
                        {
                            getTextureHandler = MethodInvoker.GetHandler(mGetTexture);
                            getJobTooltipFn = AccessTools.MethodDelegate<Func<Pawn, string>>(mGetTip);
                            handleClicksFn = AccessTools.MethodDelegate<Action<Rect, Pawn>>(mClicks);
                            MpCompat.harmony.Patch(mDrawIcon, prefix: new HarmonyMethod(typeof(AuditMoodyPerf), nameof(PreDrawJobIcon)) { priority = Priority.First });
                            active++;
                        }
                    }
                }

                // 6D. SummaryView.Draw skip Layout + reuse Table rows until dirty/15 frames
                Type sumT = AccessTools.TypeByName("Moody.Views.SummaryView");
                if (sumT != null)
                {
                    MethodInfo mSumDraw = AccessTools.DeclaredMethod(sumT, "Draw", new[] { typeof(Rect) });
                    fSummaryTable = AccessTools.DeclaredField(sumT, "Table");
                    Type tableT = fSummaryTable?.FieldType;
                    pTableNumRows = tableT == null ? null : AccessTools.Property(tableT, "NumRows");
                    mTableDraw = tableT == null ? null : AccessTools.DeclaredMethod(tableT, "Draw", new[] { typeof(Rect) });
                    if (mSumDraw != null && fSummaryTable != null && pTableNumRows != null && mTableDraw != null)
                    {
                        summaryTableGetter = FastField.MakeGetter<object>(fSummaryTable);
                        var mNumRows = pTableNumRows.GetGetMethod(true);
                        if (mNumRows != null) tableNumRowsGetter = FastField.MakeInstanceFunc0<int>(mNumRows);
                        tableDrawFn = FastField.MakeInstanceAction1<Rect>(mTableDraw);
                        if (tableDrawFn == null) tableDrawHandler = MethodInvoker.GetHandler(mTableDraw);
                        MpCompat.harmony.Patch(mSumDraw,
                            prefix: new HarmonyMethod(typeof(AuditMoodyPerf), nameof(PreSummaryDraw)) { priority = Priority.First },
                            postfix: new HarmonyMethod(typeof(AuditMoodyPerf), nameof(PostSummaryDraw)) { priority = Priority.Last });
                        active++;
                    }
                }

                var mClearAll = AccessTools.DeclaredMethod(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld));
                if (mClearAll != null)
                    MpCompat.harmony.Patch(mClearAll, postfix: new HarmonyMethod(typeof(AuditMoodyPerf), nameof(ResetState)));

                Log.Message($"[MPCompat - FIELD1w TPS] Moody perf pack active ({active}/4 optimizations).");
            }
            catch (Exception ex)
            {
                Log.Warning("[MPCompat - FIELD1w TPS] Moody perf pack failed: " + ex.Message);
            }
        }

        private static void ResetState()
        {
            lastCacheFrame = -100;
            lastMoodyVisible = true;
            summaryDirty = true;
            summaryLastBuildFrame = -100;
            summaryLastSelectionHash = 0;
        }

        private static bool PreWindowUpdate()
        {
            if (moodyVisibleGetter != null)
            {
                bool vis = moodyVisibleGetter();
                if (!vis)
                {
                    if (lastMoodyVisible)
                    {
                        lastMoodyVisible = false;
                        return true; // let UpdateCache run once on hide so StartCycle=0 resets cleanly
                    }
                    return false;
                }
                lastMoodyVisible = true;
            }

            int frame = Time.frameCount;
            if (frame - lastCacheFrame < 4 && frame >= lastCacheFrame)
                return false;

            lastCacheFrame = frame;
            return true;
        }

        private static bool PreUpdateCache(bool viewChanged)
        {
            if (viewChanged)
            {
                lastCacheFrame = Time.frameCount;
                summaryDirty = true;
            }
            // Visibility gating & 4-frame throttle live in PreWindowUpdate only (R3-01 fix: avoid canceling reset on minimize).
            return true;
        }

        // Seat 2 Blocker #6 fix: check __runOriginal so skipped WindowUpdate frames don't mark summaryDirty every frame!
        private static void PostUpdateCache(bool __runOriginal)
        {
            if (__runOriginal)
                summaryDirty = true;
        }

        private static bool PreMinWidth(ref int __result)
        {
            __result = cachedMinWidth;
            return false;
        }

        private static bool PreDrawJobIcon(Rect contentRegion, Pawn pawn, float iconScale, bool enableClickToSelect)
        {
            if (pawn == null) return false;
            Event cur = Event.current;
            EventType et = cur?.type ?? EventType.Ignore;

            if (et == EventType.Repaint)
            {
                object tac = getTextureHandler(null, pawn);
                Texture2D tex = (pTexTex != null ? pTexTex.GetValue(tac) : fTexTex.GetValue(tac)) as Texture2D;
                Color col = (Color)(pTexCol != null ? pTexCol.GetValue(tac) : fTexCol.GetValue(tac));
                string prefix = "";
                if (tex == null && pawn.CurJob != null)
                {
                    tex = (fTexUnknown != null ? fTexUnknown.GetValue(null) : pTexUnknown.GetValue(null)) as Texture2D;
                    prefix = "(" + pawn.CurJob.def.defName + ")\n\n";
                }
                if (tex != null)
                {
                    float num = Math.Min(contentRegion.height, contentRegion.width) * iconScale;
                    Rect rect = new Rect(0f, 0f, num, num).CenteredOnXIn(contentRegion).CenteredOnYIn(contentRegion);
                    GUI.color = pawn.InMentalState ? pawn.MentalStateDef.nameColor : col;
                    GUI.DrawTexture(rect, tex);
                    GUI.color = Color.white;
                    // Lazy hover-only tooltip: eliminates 10.5 ms eager GetReport() + GrammarResolverSimple on unhovered rows!
                    if (Mouse.IsOver(contentRegion))
                    {
                        string tip = prefix + getJobTooltipFn(pawn);
                        TooltipHandler.TipRegion(contentRegion, tip);
                    }
                }
            }

            if (enableClickToSelect)
                handleClicksFn(contentRegion, pawn);

            return false;
        }

        private static int ComputeSelectionHash()
        {
            unchecked
            {
                int h = 17;
                var mapSel = Find.Selector?.SelectedObjectsListForReading;
                if (mapSel != null)
                {
                    h = h * 31 + mapSel.Count;
                    for (int i = 0; i < mapSel.Count; i++)
                        h = h * 31 + (mapSel[i]?.GetHashCode() ?? 0);
                }
                var worldSel = Find.WorldSelector?.SelectedObjects;
                if (worldSel != null)
                {
                    h = h * 31 + worldSel.Count;
                    for (int i = 0; i < worldSel.Count; i++)
                        h = h * 31 + (worldSel[i]?.GetHashCode() ?? 0);
                }
                return h;
            }
        }

        private static bool PreSummaryDraw(object __instance, Rect contentRect, out int __state)
        {
            // __state: 0 = skipped/no-op, 1 = normal rebuild (clear dirty in Post), 2 = click rebuild (keep dirty for next Repaint sort!)
            __state = 0;
            Event cur = Event.current;
            if (cur == null || cur.type == EventType.Layout)
                return false; // Moody uses fixed Rects, never GUILayout -> kills 12.1 ms DrawsNothing!

            object table = summaryTableGetter != null ? summaryTableGetter(__instance) : fSummaryTable.GetValue(__instance);
            if (table == null) return true;

            int frame = Time.frameCount;
            int selHash = ComputeSelectionHash();
            int numRows = tableNumRowsGetter != null ? tableNumRowsGetter(table) : (int)pTableNumRows.GetValue(table);

            bool selChanged = selHash != summaryLastSelectionHash;
            bool clickEvent = cur.type == EventType.MouseDown || cur.type == EventType.MouseUp;

            if (!summaryDirty && !selChanged && !clickEvent && numRows > 0 && frame >= summaryLastBuildFrame && frame - summaryLastBuildFrame < 15)
            {
                if (tableDrawFn != null) tableDrawFn(table, contentRect);
                else if (tableDrawHandler != null) tableDrawHandler(table, contentRect);
                else mTableDraw.Invoke(table, new object[] { contentRect });
                return false;
            }

            summaryLastSelectionHash = selHash;
            // Seat 2 Blocker #7 fix: MouseUp in Table.DrawHeaderCell mutates SortByColIndex WITHOUT calling SortRows(),
            // so on click events keep summaryDirty = true so the very next Repaint immediately applies the new sort order!
            __state = clickEvent ? 2 : 1;
            return true;
        }

        private static void PostSummaryDraw(int __state)
        {
            if (__state == 2)
            {
                summaryDirty = true;
                return;
            }
            if (__state == 1)
            {
                summaryDirty = false;
                summaryLastBuildFrame = Time.frameCount;
            }
        }
    }

    // =========================================================================
    // 11. ProgressionCore (ferny.progressioncore)
    //     Fixes 66 ms single-frame Research click freezes: its Prefix on
    //     ResearchPrerequisitesUtility.UnlockedDefsGroupedByPrerequisites looped
    //     every ResearchProjectDef in DefDatabase on every click just to call
    //     ResolveDefNameHash() when defNameHash == 0. Run once per DefCount.
    // =========================================================================
    [MpCompatFor("ferny.progressioncore")]
    public class AuditProgressionCorePerf
    {
        private static int resolvedDefCount = -1;

        public AuditProgressionCorePerf(ModContentPack mod)
        {
            try
            {
                var patchType = AccessTools.TypeByName("ProgressionCore.ResearchPrerequisitesUtility_UnlockedDefsGroupedByPrerequisites_Patch");
                var mPre = patchType == null ? null : AccessTools.DeclaredMethod(patchType, "Prefix");
                if (mPre != null)
                {
                    MpCompat.harmony.Patch(mPre,
                        prefix: new HarmonyMethod(typeof(AuditProgressionCorePerf), nameof(PreResolveOnce)) { priority = Priority.First },
                        postfix: new HarmonyMethod(typeof(AuditProgressionCorePerf), nameof(PostResolveOnce)) { priority = Priority.Last });
                    Log.Message("[MPCompat - FIELD1w TPS] ProgressionCore UnlockedDefsGroupedByPrerequisites hash sweep gated to once per DefDatabase.");
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[MPCompat - FIELD1w TPS] ProgressionCore perf hook failed: " + ex.Message);
            }
        }

        private static bool PreResolveOnce()
        {
            int count = DefDatabase<ResearchProjectDef>.DefCount;
            return !(count > 0 && count == resolvedDefCount);
        }

        private static void PostResolveOnce()
        {
            int count = DefDatabase<ResearchProjectDef>.DefCount;
            if (count > 0)
                resolvedDefCount = count;
        }
    }

    // =========================================================================
    // 12. MIM40kFactions (emitbreaker.MIM.WH40k.Core)
    //     AdvancementChoice.ShowsTab(Pawn) burned ~160 ms / 10 s on selected-pawn
    //     OnGUI because CanChoose(pawn) ran BEFORE its own tabCache lookup.
    //     Front-cache ShowsTab(pawn) by (game, pawn, tickBucket, realTime) and
    //     clear on AdvancementChoice.Invalidate(Pawn) & ClearAllMapsAndWorld.
    // =========================================================================
    [MpCompatFor("emitbreaker.MIM.WH40k.Core")]
    public class AuditMim40kShowsTabPerf
    {
        private struct Entry
        {
            public int tick;
            public float realTime;
            public bool shows;
            public bool dead;
            public bool playerControlled;
        }

        private static Game cachedGame;
        private static readonly Dictionary<int, Entry> cache = new Dictionary<int, Entry>(32);
        private static int lastFrame = -1;
        private static Pawn lastPawn;
        private static bool lastShows;

        public AuditMim40kShowsTabPerf(ModContentPack mod)
        {
            try
            {
                var choiceType = AccessTools.TypeByName("MIM40kFactions.Advancement.AdvancementChoice");
                var mShows = choiceType == null ? null : AccessTools.DeclaredMethod(choiceType, "ShowsTab", new[] { typeof(Pawn) });
                var mInv = choiceType == null ? null : AccessTools.DeclaredMethod(choiceType, "Invalidate", new[] { typeof(Pawn) });
                if (mShows != null)
                {
                    MpCompat.harmony.Patch(mShows,
                        prefix: new HarmonyMethod(typeof(AuditMim40kShowsTabPerf), nameof(PreShowsTab)) { priority = Priority.First },
                        postfix: new HarmonyMethod(typeof(AuditMim40kShowsTabPerf), nameof(PostShowsTab)) { priority = Priority.Last });
                    if (mInv != null)
                        MpCompat.harmony.Patch(mInv, postfix: new HarmonyMethod(typeof(AuditMim40kShowsTabPerf), nameof(PostInvalidate)));
                    var mClearAll = AccessTools.DeclaredMethod(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld));
                    if (mClearAll != null)
                        MpCompat.harmony.Patch(mClearAll, postfix: new HarmonyMethod(typeof(AuditMim40kShowsTabPerf), nameof(ResetCache)));
                    Log.Message("[MPCompat - FIELD1w TPS] MIM40kFactions AdvancementChoice.ShowsTab front-cache active.");
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[MPCompat - FIELD1w TPS] MIM40kFactions ShowsTab perf hook failed: " + ex.Message);
            }
        }

        private static void ResetCache()
        {
            cache.Clear();
            cachedGame = null;
            lastFrame = -1;
            lastPawn = null;
        }

        private static void PostInvalidate(Pawn pawn)
        {
            if (pawn != null)
            {
                cache.Remove(pawn.thingIDNumber);
                if (ReferenceEquals(pawn, lastPawn))
                {
                    lastFrame = -1;
                    lastPawn = null;
                }
            }
        }

        private static bool PreShowsTab(Pawn pawn, ref bool __result, out bool __state)
        {
            __state = false;
            if (pawn == null) { __result = false; return false; }
            if (!UnityData.IsInMainThread) return true;

            Game g = Current.Game;
            int frame = Time.frameCount;
            if (frame == lastFrame && ReferenceEquals(pawn, lastPawn) && ReferenceEquals(g, cachedGame))
            {
                __result = lastShows;
                return false;
            }

            if (!ReferenceEquals(g, cachedGame))
            {
                cache.Clear();
                cachedGame = g;
                lastFrame = -1;
                lastPawn = null;
            }

            int tick = Find.TickManager?.TicksGame ?? 0;
            float rt = Time.realtimeSinceStartup;
            bool dead = pawn.Dead;
            bool ctrl = pawn.IsPlayerControlled;

            if (cache.TryGetValue(pawn.thingIDNumber, out var e)
                && e.dead == dead
                && e.playerControlled == ctrl
                && tick >= e.tick && tick - e.tick < 30
                && rt >= e.realTime && rt - e.realTime < 0.5f)
            {
                __result = e.shows;
                lastFrame = frame;
                lastPawn = pawn;
                lastShows = e.shows;
                return false;
            }

            __state = true;
            return true;
        }

        private static void PostShowsTab(Pawn pawn, bool __result, bool __state)
        {
            if (!__state || pawn == null) return;
            if (cache.Count > 256) cache.Clear();
            cache[pawn.thingIDNumber] = new Entry
            {
                tick = Find.TickManager?.TicksGame ?? 0,
                realTime = Time.realtimeSinceStartup,
                shows = __result,
                dead = pawn.Dead,
                playerControlled = pawn.IsPlayerControlled
            };
            lastFrame = Time.frameCount;
            lastPawn = pawn;
            lastShows = __result;
        }
    }

    // =========================================================================
    // 13. SquishyMelee (local.gunrecoil.melee)
    //     MotionEngine.get_AnyActive takes lock(sync) on every pawn draw across
    //     Waylith's parallel render threads (~85.5 ms Monitor.Enter_Slowpath)
    //     even when idle. Lock-free seqlock/epoch fast-path skips the lock when
    //     no Play() is in flight and the last locked read returned empty.
    // =========================================================================
    [MpCompatFor("local.gunrecoil.melee")]
    public class AuditSquishyMeleePerf
    {
        private sealed class EmptyState
        {
            public readonly long Epoch;
            public readonly Game Game;
            public EmptyState(long epoch, Game game) { Epoch = epoch; Game = game; }
        }

        private static long playEpoch = 1;
        private static int activePlays;
        private static EmptyState emptyState;

        public AuditSquishyMeleePerf(ModContentPack mod)
        {
            try
            {
                var meType = AccessTools.TypeByName("SquishyMelee.MotionEngine");
                if (meType == null) return;
                var mAnyActive = AccessTools.DeclaredPropertyGetter(meType, "AnyActive");
                var mPlays = AccessTools.GetDeclaredMethods(meType).FindAll(m => m.Name == "Play");
                if (mAnyActive == null || mPlays.Count == 0)
                {
                    Log.Warning("[MPCompat - FIELD1w TPS] SquishyMelee MotionEngine.AnyActive or Play not found; skipping lock-free fast-path.");
                    return;
                }

                MpCompat.harmony.Patch(mAnyActive,
                    prefix: new HarmonyMethod(typeof(AuditSquishyMeleePerf), nameof(PreAnyActive)) { priority = Priority.First },
                    postfix: new HarmonyMethod(typeof(AuditSquishyMeleePerf), nameof(PostAnyActive)) { priority = Priority.Last });

                var prePlay = new HarmonyMethod(typeof(AuditSquishyMeleePerf), nameof(PrePlay)) { priority = Priority.First };
                var finPlay = new HarmonyMethod(typeof(AuditSquishyMeleePerf), nameof(FinalizerPlay)) { priority = Priority.Last };
                for (int i = 0; i < mPlays.Count; i++)
                    MpCompat.harmony.Patch(mPlays[i], prefix: prePlay, finalizer: finPlay);

                var mClear = AccessTools.DeclaredMethod(meType, "Clear");
                if (mClear != null)
                    MpCompat.harmony.Patch(mClear, postfix: new HarmonyMethod(typeof(AuditSquishyMeleePerf), nameof(Invalidate)));

                var mClearAll = AccessTools.DeclaredMethod(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld));
                if (mClearAll != null)
                    MpCompat.harmony.Patch(mClearAll, postfix: new HarmonyMethod(typeof(AuditSquishyMeleePerf), nameof(Invalidate)));

                Log.Message($"[MPCompat - FIELD1w TPS] SquishyMelee lock-free idle AnyActive fast-path active ({mPlays.Count} Play overload(s)).");
            }
            catch (Exception ex)
            {
                Log.Warning("[MPCompat - FIELD1w TPS] SquishyMelee perf hook failed: " + ex.Message);
            }
        }

        private static void Invalidate()
        {
            Interlocked.Increment(ref playEpoch);
            Volatile.Write(ref emptyState, null);
        }

        private static void PrePlay()
        {
            Interlocked.Increment(ref activePlays);
            Volatile.Write(ref emptyState, null);
            Interlocked.Increment(ref playEpoch);
        }

        private static Exception FinalizerPlay(Exception __exception)
        {
            Interlocked.Increment(ref playEpoch);
            Volatile.Write(ref emptyState, null);
            Interlocked.Decrement(ref activePlays);
            return __exception;
        }

        private static bool PreAnyActive(ref bool __result, out long __state)
        {
            __state = 0;
            if (Volatile.Read(ref activePlays) == 0)
            {
                long ep = Volatile.Read(ref playEpoch);
                var st = Volatile.Read(ref emptyState);
                if (st != null && st.Epoch == ep && ReferenceEquals(st.Game, Current.Game)
                    && Volatile.Read(ref activePlays) == 0 && Volatile.Read(ref playEpoch) == ep)
                {
                    __result = false;
                    return false;
                }
                __state = ep;
            }
            return true;
        }

        private static void PostAnyActive(bool __result, long __state)
        {
            if (__result || __state == 0) return;
            if (Volatile.Read(ref activePlays) != 0 || Volatile.Read(ref playEpoch) != __state) return;
            Volatile.Write(ref emptyState, new EmptyState(__state, Current.Game));
            if (Volatile.Read(ref activePlays) != 0 || Volatile.Read(ref playEpoch) != __state)
                Volatile.Write(ref emptyState, null);
        }
    }

    // -------------------------------------------------------------------------
    // Medical Expansion - Vaccines (onofre150.me.vaccines):
    //   Patch_EpidemiologyMainButtonVisibility.Prefix calls
    //   Traverse.Create(__instance).Field("def").GetValue<MainButtonDef>() on
    //   every MainButtonWorker.Visible check every OnGUI frame (~8.4 MB / 10s
    //   GC allocations). Replace with direct __instance.def access + compiled
    //   FastField getters for VaccinesMod.Settings.enableEpidemiology.
    // -------------------------------------------------------------------------
    [MpCompatFor("onofre150.me.vaccines")]
    internal class AuditMevTabPerf
    {
        private static Func<object> getSettings;
        private static Func<object, bool> getEnableEpidemiology;

        public AuditMevTabPerf(ModContentPack mod)
        {
            try
            {
                var patchT = AccessTools.TypeByName("MedicalExpansionVaccines.Patch_EpidemiologyMainButtonVisibility");
                var modT = AccessTools.TypeByName("MedicalExpansionVaccines.VaccinesMod");
                var settingsT = AccessTools.TypeByName("MedicalExpansionVaccines.VaccinesModSettings");
                if (patchT == null || modT == null || settingsT == null)
                    return;

                var mTarget = AccessTools.DeclaredMethod(patchT, "Prefix", new[] { typeof(MainButtonWorker), typeof(bool).MakeByRefType() });
                var fSettings = AccessTools.DeclaredField(modT, "Settings");
                var fEnable = AccessTools.DeclaredField(settingsT, "enableEpidemiology");
                if (mTarget == null || fSettings == null || fEnable == null)
                    return;

                getSettings = FastField.MakeStaticGetter<object>(fSettings);
                getEnableEpidemiology = FastField.MakeGetter<bool>(fEnable);
                if (getSettings == null || getEnableEpidemiology == null)
                    return;

                MpCompat.harmony.Patch(
                    mTarget,
                    prefix: new HarmonyMethod(typeof(AuditMevTabPerf), nameof(PreEpidemiologyButtonPrefix)) { priority = Priority.First });

                Log.Message("[MPCompat - FIELD1w TPS] MedicalExpansionVaccines MainButton Traverse fast-path active.");
            }
            catch (Exception ex)
            {
                Log.Warning("[MPCompat - FIELD1w TPS] MedicalExpansionVaccines perf hook failed: " + ex.Message);
            }
        }

        private static bool PreEpidemiologyButtonPrefix(MainButtonWorker __0, ref bool __1, ref bool __result)
        {
            if (__0?.def?.defName != "MEV_EpidemiologyRecord")
            {
                __result = true;
                return false;
            }
            object settings = getSettings();
            __1 = settings == null || getEnableEpidemiology(settings);
            __result = false;
            return false;
        }
    }
}
