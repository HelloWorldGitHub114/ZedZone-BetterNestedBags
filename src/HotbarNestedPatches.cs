using System;
using System.Collections.Generic;
using HarmonyLib;

namespace ZedZone.BetterNestedBags
{
    /// <summary>
    /// 快捷栏套包物品使用与差集订阅管理：
    /// 1. 修复放入套包内的药品、食物、熟食、饮品、投掷物与武器绑定到快捷栏后无法直接使用或计数遗漏的问题；
    /// 2. 按面板记录本模组额外订阅的嵌套子包集合，在拓扑变化、面板销毁与插件卸载时精确差集解绑，避免移出背包继续触发旧快捷栏刷新。
    /// </summary>
    internal static class HotbarNestedHelper
    {
        private sealed class PanelSubState
        {
            internal ShortcutPanel Panel;
            internal InventoryPanel.OnRefreshDelegate Handler;
            internal readonly Dictionary<IntPtr, InventoryData> Subscribed = new Dictionary<IntPtr, InventoryData>(16);
        }

        private static readonly Dictionary<IntPtr, PanelSubState> s_panelSubs = new Dictionary<IntPtr, PanelSubState>(4);
        private static readonly List<IntPtr> s_removeKeys = new List<IntPtr>(16);
        private static readonly HashSet<IntPtr> s_desiredPtrs = new HashSet<IntPtr>(32);

        internal static bool IsEnabled =>
            Plugin.EnableNestedHotbar != null && Plugin.EnableNestedHotbar.Value;

        internal static void SyncPanelSubscriptions(ShortcutPanel panel, HumanCharacterController player)
        {
            if (panel == null || !NestedBagCore.IsLocalPlayer(player)) return;
            IntPtr panelPtr = NestedBagCore.Ptr(panel);
            if (panelPtr == IntPtr.Zero) return;

            var cd = NestedBagCore.LocalPlayerCharacterData;
            if (cd == null)
            {
                UnsubscribePanel(panelPtr);
                return;
            }

            if (!s_panelSubs.TryGetValue(panelPtr, out var state) || state.Panel == null || NestedBagCore.Ptr(state.Panel) != panelPtr)
            {
                if (state != null)
                    UnsubscribeState(state);

                Action<InventoryData> managedCb = panel.OnPlayerInventoryChanged;
                state = new PanelSubState
                {
                    Panel = panel,
                    Handler = (InventoryPanel.OnRefreshDelegate)managedCb
                };
                s_panelSubs[panelPtr] = state;
            }

            var nested = NestedBagCore.GetLocalPlayerExtraNested(cd);
            s_desiredPtrs.Clear();
            for (int i = 0; i < nested.Count; i++)
            {
                IntPtr p = NestedBagCore.Ptr(nested[i]);
                if (p != IntPtr.Zero)
                    s_desiredPtrs.Add(p);
            }

            // 1. 解除已移出随身树的旧子包订阅
            s_removeKeys.Clear();
            foreach (var kv in state.Subscribed)
            {
                if (!s_desiredPtrs.Contains(kv.Key))
                    s_removeKeys.Add(kv.Key);
            }

            for (int i = 0; i < s_removeKeys.Count; i++)
            {
                IntPtr k = s_removeKeys[i];
                if (state.Subscribed.TryGetValue(k, out var oldInv) && oldInv != null)
                {
                    try { oldInv.onChangeAction -= state.Handler; }
                    catch { }
                }
                state.Subscribed.Remove(k);
            }
            s_removeKeys.Clear();

            // 2. 补充订阅新纳入随身树的嵌套子包
            for (int i = 0; i < nested.Count; i++)
            {
                var inv = nested[i];
                IntPtr p = NestedBagCore.Ptr(inv);
                if (p == IntPtr.Zero || state.Subscribed.ContainsKey(p)) continue;

                try
                {
                    inv.onChangeAction -= state.Handler;
                    inv.onChangeAction += state.Handler;
                    state.Subscribed[p] = inv;
                }
                catch (Exception ex)
                {
                    Plugin.LogOnce("hotbar_sub_inv", ex);
                }
            }

            s_desiredPtrs.Clear();
        }

        internal static void UnsubscribePanel(ShortcutPanel panel)
        {
            if (panel == null) return;
            UnsubscribePanel(NestedBagCore.Ptr(panel));
        }

        private static void UnsubscribePanel(IntPtr panelPtr)
        {
            if (panelPtr == IntPtr.Zero) return;
            if (!s_panelSubs.TryGetValue(panelPtr, out var state)) return;
            UnsubscribeState(state);
            s_panelSubs.Remove(panelPtr);
        }

        internal static void UnsubscribeAll()
        {
            foreach (var kv in s_panelSubs)
                UnsubscribeState(kv.Value);
            s_panelSubs.Clear();
            s_removeKeys.Clear();
            s_desiredPtrs.Clear();
        }

        private static void UnsubscribeState(PanelSubState state)
        {
            if (state == null || state.Handler == null) return;
            foreach (var kv in state.Subscribed)
            {
                var inv = kv.Value;
                if (inv == null) continue;
                try { inv.onChangeAction -= state.Handler; }
                catch { }
            }
            state.Subscribed.Clear();
        }

        internal static Il2CppSystem.Collections.Generic.List<ItemData> CollectAllById(CharacterData cd, int itemId)
        {
            if (cd == null || itemId < 0) return null;
            var invs = NestedBagCore.GetLocalPlayerAllCarried(cd);
            if (invs.Count == 0) return null;

            Il2CppSystem.Collections.Generic.List<ItemData> list = null;
            for (int i = 0; i < invs.Count; i++)
            {
                var inv = invs[i];
                if (!NestedBagCore.HasItems(inv)) continue;
                var found = inv.GetItemListById(itemId);
                if (found == null) continue;
                int fCount = found.Count;
                if (fCount == 0) continue;

                list ??= new Il2CppSystem.Collections.Generic.List<ItemData>();
                for (int j = 0; j < fCount; j++)
                    list.Add(found[j]);
            }
            return list;
        }
    }

    /// <summary>
    /// 当表层背包与口袋找不到快捷栏对应的消耗品/工具时，递归随身套包按烹饪状态与新鲜度挑选可用物品。
    /// </summary>
    [HarmonyPatch(typeof(ShortcutManager), nameof(ShortcutManager.ResolveFreshestItem),
        typeof(int), typeof(int))]
    internal static class Patch_ShortcutManager_ResolveFreshestItem
    {
        [HarmonyPostfix]
        private static void Postfix(ShortcutManager __instance, int itemId, int cookState, ref ItemData __result)
        {
            if (__result != null || !HotbarNestedHelper.IsEnabled) return;
            if (__instance == null || itemId < 0) return;

            try
            {
                var cd = NestedBagCore.LocalPlayerCharacterData;
                if (cd == null) return;

                var carried = HotbarNestedHelper.CollectAllById(cd, itemId);
                if (carried == null || carried.Count == 0) return;

                var filtered = cookState >= 0
                    ? __instance.FilterByCookState(carried, cookState)
                    : carried;
                if (filtered == null || filtered.Count == 0) return;

                __result = __instance.GetFreshestItem(filtered);
                if (__result != null && Plugin.VerboseLog != null && Plugin.VerboseLog.Value)
                    Plugin.LogVerbose($"Hotbar resolved nested itemId={itemId} cookState={cookState}");
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("hotbar_resolve", ex);
            }
        }
    }

    /// <summary>
    /// 补齐快捷栏上可烹饪食物（cookState >= 0）及其他物品的随身套包总数统计。
    /// 当角色递归开关启用时，原版 GetItemNumberByIdAndCookState 内部调用的 GetAllItemListById / GetTotalItemNumberByID 已完整涵盖全部套包，此处直接跳过避免冗余双扫。
    /// </summary>
    [HarmonyPatch(typeof(ShortcutManager), nameof(ShortcutManager.GetItemNumberByIdAndCookState),
        typeof(int), typeof(int))]
    internal static class Patch_ShortcutManager_GetItemNumberByIdAndCookState
    {
        [HarmonyPostfix]
        private static void Postfix(int itemId, int cookState, ref int __result)
        {
            if (!HotbarNestedHelper.IsEnabled || itemId < 0) return;
            if (CharacterRecursionGuard.IsEnabled) return;

            try
            {
                var cd = NestedBagCore.LocalPlayerCharacterData;
                if (cd == null) return;

                var invs = NestedBagCore.GetLocalPlayerAllCarried(cd);
                if (invs.Count == 0) return;

                var mgr = cookState >= 0 ? ItemManager.instance : null;
                float total = 0f;
                for (int i = 0; i < invs.Count; i++)
                {
                    var inv = invs[i];
                    if (!NestedBagCore.HasItems(inv)) continue;

                    if (cookState < 0)
                    {
                        total += inv.GetTotalItemNumberByID(itemId);
                    }
                    else
                    {
                        var found = inv.GetItemListById(itemId);
                        if (found == null) continue;
                        int fCount = found.Count;
                        for (int j = 0; j < fCount; j++)
                        {
                            var it = found[j];
                            if (it == null) continue;
                            if (mgr != null && mgr.GetCookStateBucket(it) != cookState)
                                continue;
                            total += it.itemNumberFloat;
                        }
                    }
                }

                int count = (int)Math.Floor(total + 1e-4f);
                if (count > __result)
                    __result = count;
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("hotbar_count", ex);
            }
        }
    }

    /// <summary>
    /// 支持通过普通物品快捷槽直接切换装备放在套包或衣服口袋中的近战/远程武器。
    /// </summary>
    [HarmonyPatch(typeof(ShortcutManager), nameof(ShortcutManager.SelectShortcut), typeof(ShortcutData))]
    internal static class Patch_ShortcutManager_SelectShortcut_Weapon
    {
        [HarmonyPrefix]
        private static bool Prefix(ShortcutManager __instance, ShortcutData m_shotcutData)
        {
            if (!HotbarNestedHelper.IsEnabled || __instance == null || m_shotcutData == null) return true;

            try
            {
                var player = NestedBagCore.LocalPlayer;
                var cd = NestedBagCore.LocalPlayerCharacterData;
                if (player == null || cd == null || cd.inventoryData == null) return true;

                // 仅处理普通物品快捷槽（跳过主武器槽 0..2，且 ActionType 为普通物品 0）
                if (m_shotcutData.shotcutIndex >= 0 && m_shotcutData.shotcutIndex < 3) return true;
                if ((int)m_shotcutData.actionType != 0) return true;

                var item = m_shotcutData.itemData;
                if (item == null) return true;

                var attr = NestedBagCore.GetAttr(item.itemId);
                if (attr == null) return true;
                if (attr.itemType != ItemType.MeleeWeapon && attr.itemType != ItemType.RangedWeapon)
                    return true;

                // 已在主背包内则沿用原版流程
                var mainList = cd.inventoryData.itemList;
                if (mainList != null && mainList.Contains(item))
                    return true;

                // 存在于随身套包或衣服口袋内时直接装备
                var ownerInv = NestedBagCore.FindOwnerInAllCarried(cd, item);
                if (ownerInv == null) return true;

                if (!ShortcutManager.TryReleaseLiftingBlueprint())
                    return false;

                __instance.selectedShortcutData = m_shotcutData;
                if (attr.itemType == ItemType.MeleeWeapon)
                    player.EquipMeleeWeapon(item, true);
                else
                    player.EquipRangedWeapon(item, true);

                if (Plugin.VerboseLog != null && Plugin.VerboseLog.Value)
                    Plugin.LogVerbose($"Hotbar equipped nested weapon itemId={item.itemId}");
                return false;
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("hotbar_weapon", ex);
                return true;
            }
        }
    }

    /// <summary>
    /// 补全手持物品在角色随身容器中的持有检查，确保快捷栏掏出的套包内绷带、食物、饮料、投掷物与部署物正常生效。
    /// </summary>
    [HarmonyPatch(typeof(HumanCharacterController), nameof(HumanCharacterController.IsItemOnCharacterInventories),
        typeof(ItemData))]
    internal static class Patch_HumanCharacterController_IsItemOnCharacterInventories
    {
        [HarmonyPostfix]
        private static void Postfix(HumanCharacterController __instance, ItemData itemData, ref bool __result)
        {
            if (__result || !HotbarNestedHelper.IsEnabled || itemData == null) return;

            try
            {
                if (!NestedBagCore.IsLocalPlayer(__instance)) return;
                var cd = NestedBagCore.LocalPlayerCharacterData;
                if (cd != null && NestedBagCore.FindOwnerInExtraNestedLive(cd, itemData) != null)
                    __result = true;
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("hotbar_is_on_char", ex);
            }
        }
    }

    /// <summary>
    /// 快捷栏刷新容器订阅时按差集同步嵌套子包监听（增补新子包、解绑旧子包）。
    /// </summary>
    [HarmonyPatch(typeof(ShortcutPanel), nameof(ShortcutPanel.RefreshInventorySubscriptions),
        typeof(HumanCharacterController))]
    internal static class Patch_ShortcutPanel_RefreshInventorySubscriptions
    {
        [HarmonyPostfix]
        private static void Postfix(ShortcutPanel __instance, HumanCharacterController player)
        {
            if (!HotbarNestedHelper.IsEnabled || __instance == null) return;

            try
            {
                if (!NestedBagCore.IsLocalPlayer(player)) return;
                NestedBagCore.InvalidatePlayerBagCache();
                HotbarNestedHelper.SyncPanelSubscriptions(__instance, player);
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("hotbar_sub", ex);
            }
        }
    }

    /// <summary>
    /// 快捷栏销毁前清理本模组挂在嵌套子包上的所有监听。
    /// </summary>
    [HarmonyPatch(typeof(ShortcutPanel), nameof(ShortcutPanel.OnDestroy))]
    internal static class Patch_ShortcutPanel_OnDestroy
    {
        [HarmonyPrefix]
        private static void Prefix(ShortcutPanel __instance)
        {
            try
            {
                HotbarNestedHelper.UnsubscribePanel(__instance);
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("hotbar_destroy", ex);
            }
        }
    }
}
