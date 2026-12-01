using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace ZedZone.BetterNestedBags
{
    /// <summary>
    /// 制作合成与商人交易套包补丁：
    /// 1. 工作台/熔炉/便携合成识别玩家套包与附近箱子内套包的原料，精确维护 localSourceCount 分界线；
    ///    附近箱子展开结果按帧号 + 拓扑版本 + 外部包版本 + 深度上限独立缓存，避免同帧移包或局部去重串味；
    /// 2. 取消制作时支持向嵌套子包返还工具耐久；
    /// 3. 商人买卖、货币找零与批量售卖实时读取玩家随身套包，不受跨模组暂移缓存污染。
    /// </summary>
    [HarmonyPatch]
    internal static class Patch_CraftPanel_GetCraftSourceInventories
    {
        private static readonly List<InventoryData> s_nearbyNestedCache = new List<InventoryData>(32);

        private static int s_nearbyCacheFrame = -1;
        private static int s_nearbyCacheTopoVer = -1;
        private static int s_nearbyCacheExtVer = -1;
        private static int s_nearbyCacheMaxDepth = -1;
        private static long s_nearbyCacheSig;

        internal static void ClearCaches()
        {
            s_nearbyNestedCache.Clear();
            s_nearbyCacheFrame = -1;
            s_nearbyCacheTopoVer = -1;
            s_nearbyCacheExtVer = -1;
            s_nearbyCacheMaxDepth = -1;
            s_nearbyCacheSig = 0;
        }

        [HarmonyTargetMethod]
        private static MethodBase TargetMethod()
        {
            return AccessTools.Method(
                typeof(CraftPanel),
                nameof(CraftPanel.GetCraftSourceInventories),
                new[] { typeof(int).MakeByRefType() });
        }

        [HarmonyPostfix]
        private static void Postfix(
            ref int localSourceCount,
            Il2CppSystem.Collections.Generic.List<InventoryData> __result)
        {
            if (Plugin.EnableNestedCrafting == null || !Plugin.EnableNestedCrafting.Value) return;
            if (__result == null) return;
            int origCount = __result.Count;
            if (origCount == 0) return;

            var scratch = NestedBagCore.RentScratch();
            try
            {
                int clampedLocal = Math.Clamp(localSourceCount, 0, origCount);
                var visited = scratch.Visited;
                var localSeeds = scratch.ListA;
                var nearbySeeds = scratch.ListB;
                var localNested = scratch.ListC;

                long nearbySig = 17;
                for (int i = 0; i < origCount; i++)
                {
                    var inv = __result[i];
                    if (inv == null) continue;
                    IntPtr p = NestedBagCore.Ptr(inv);
                    if (p != IntPtr.Zero)
                        visited.Add(p);

                    if (i < clampedLocal)
                    {
                        localSeeds.Add(inv);
                    }
                    else
                    {
                        nearbySeeds.Add(inv);
                        nearbySig = unchecked(nearbySig * 31L + p.ToInt64());
                    }
                }

                // 1. 玩家随身嵌套子包优先走缓存（拓扑版本实时受控），工作台/非随身本地容器仅补充其自身子包
                var playerCd = NestedBagCore.LocalPlayerCharacterData;
                if (playerCd != null)
                {
                    var extraCarried = NestedBagCore.GetLocalPlayerExtraNested(playerCd);
                    for (int i = 0; i < extraCarried.Count; i++)
                    {
                        var inv = extraCarried[i];
                        IntPtr p = NestedBagCore.Ptr(inv);
                        if (p != IntPtr.Zero && visited.Add(p))
                            localNested.Add(inv);
                    }
                }

                for (int i = localSeeds.Count - 1; i >= 0; i--)
                {
                    if (NestedBagCore.TryCheckOwnedByLocalPlayerFast(localSeeds[i], out _))
                        localSeeds.RemoveAt(i);
                }
                if (localSeeds.Count > 0)
                    NestedBagCore.CollectDescendantInventoriesInto(localSeeds, visited, localNested);

                if (localNested.Count > 0)
                {
                    int insertPos = clampedLocal;
                    for (int i = 0; i < localNested.Count; i++)
                    {
                        __result.Insert(insertPos, localNested[i]);
                        insertPos++;
                    }
                    localSourceCount = insertPos;
                }

                // 2. 附近储物箱内部的套包子包使用独立 visited 展开并按帧+双版本号缓存，再与本地来源去重合并
                if (Plugin.IncludeNearbyContainerNestedBags != null &&
                    Plugin.IncludeNearbyContainerNestedBags.Value &&
                    nearbySeeds.Count > 0)
                {
                    int frame = Time.frameCount;
                    int topoVer = NestedBagCore.TopologyVersion;
                    int extVer = NestedBagCore.ExternalBagVersion;
                    int maxDepth = NestedBagCore.EffectiveMaxDepth;

                    if (frame != s_nearbyCacheFrame ||
                        topoVer != s_nearbyCacheTopoVer ||
                        extVer != s_nearbyCacheExtVer ||
                        maxDepth != s_nearbyCacheMaxDepth ||
                        nearbySig != s_nearbyCacheSig)
                    {
                        s_nearbyNestedCache.Clear();
                        var nearbyVisited = scratch.SecondaryVisited;
                        nearbyVisited.Clear();
                        NestedBagCore.CollectDescendantInventoriesInto(nearbySeeds, nearbyVisited, s_nearbyNestedCache);
                        s_nearbyCacheFrame = frame;
                        s_nearbyCacheTopoVer = topoVer;
                        s_nearbyCacheExtVer = extVer;
                        s_nearbyCacheMaxDepth = maxDepth;
                        s_nearbyCacheSig = nearbySig;
                    }

                    for (int i = 0; i < s_nearbyNestedCache.Count; i++)
                    {
                        var inv = s_nearbyNestedCache[i];
                        IntPtr p = NestedBagCore.Ptr(inv);
                        if (p != IntPtr.Zero && visited.Add(p))
                            __result.Add(inv);
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("craft_sources", ex);
            }
            finally
            {
                NestedBagCore.ReturnScratch(scratch);
            }
        }
    }

    /// <summary>
    /// 取消制作序列时，确保能把预扣的工具耐久正确返还给套包里的工具。
    /// </summary>
    [HarmonyPatch(typeof(CraftPanel), nameof(CraftPanel.GetToolDurabilityRefundInventories))]
    internal static class Patch_CraftPanel_GetToolDurabilityRefundInventories
    {
        [HarmonyPostfix]
        private static void Postfix(Il2CppSystem.Collections.Generic.List<InventoryData> __result)
        {
            if (Plugin.EnableNestedCrafting == null || !Plugin.EnableNestedCrafting.Value) return;
            if (__result == null) return;

            var scratch = NestedBagCore.RentScratch();
            try
            {
                var visited = scratch.Visited;
                var nonPlayerSeeds = scratch.ListA;
                var nested = scratch.ListB;

                int count = __result.Count;
                for (int i = 0; i < count; i++)
                {
                    var inv = __result[i];
                    if (inv == null) continue;
                    IntPtr p = NestedBagCore.Ptr(inv);
                    if (p != IntPtr.Zero) visited.Add(p);
                    if (!NestedBagCore.TryCheckOwnedByLocalPlayerFast(inv, out _))
                        nonPlayerSeeds.Add(inv);
                }

                var cd = NestedBagCore.LocalPlayerCharacterData;
                if (cd != null)
                {
                    var liveExtra = scratch.ListC;
                    NestedBagCore.CollectLocalPlayerExtraNestedLive(cd, liveExtra);
                    for (int i = 0; i < liveExtra.Count; i++)
                    {
                        var inv = liveExtra[i];
                        IntPtr p = NestedBagCore.Ptr(inv);
                        if (p != IntPtr.Zero && visited.Add(p))
                            __result.Add(inv);
                    }
                }

                if (nonPlayerSeeds.Count > 0)
                {
                    NestedBagCore.CollectDescendantInventoriesInto(nonPlayerSeeds, visited, nested);
                    for (int i = 0; i < nested.Count; i++)
                        __result.Add(nested[i]);
                }
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("craft_refund", ex);
            }
            finally
            {
                NestedBagCore.ReturnScratch(scratch);
            }
        }
    }

    /// <summary>
    /// 商人系统全递归：GetAllCharacterItems、购买扣币、批量出售与持有判断均依赖此方法。
    /// 采用实时遍历且不覆写长寿命缓存，确保与收藏保护暂移逻辑同时加载时不会丢失已归还的背包。
    /// </summary>
    [HarmonyPatch(typeof(NPCInteractController), nameof(NPCInteractController.GetAllCharacterInventories))]
    internal static class Patch_NPCInteractController_GetAllCharacterInventories
    {
        [HarmonyPostfix]
        private static void Postfix(Il2CppSystem.Collections.Generic.List<InventoryData> __result)
        {
            if (Plugin.EnableNestedTrading == null || !Plugin.EnableNestedTrading.Value) return;
            if (__result == null) return;

            var scratch = NestedBagCore.RentScratch();
            try
            {
                var cd = NestedBagCore.LocalPlayerCharacterData;
                if (cd == null) return;

                var extra = scratch.ListC;
                NestedBagCore.CollectLocalPlayerExtraNestedLive(cd, extra);
                if (extra.Count == 0) return;

                var visited = scratch.Visited;
                int count = __result.Count;
                for (int i = 0; i < count; i++)
                {
                    IntPtr p = NestedBagCore.Ptr(__result[i]);
                    if (p != IntPtr.Zero) visited.Add(p);
                }

                for (int i = 0; i < extra.Count; i++)
                {
                    var inv = extra[i];
                    IntPtr p = NestedBagCore.Ptr(inv);
                    if (p != IntPtr.Zero && visited.Add(p))
                        __result.Add(inv);
                }
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("trade_invs", ex);
            }
            finally
            {
                NestedBagCore.ReturnScratch(scratch);
            }
        }
    }
}
