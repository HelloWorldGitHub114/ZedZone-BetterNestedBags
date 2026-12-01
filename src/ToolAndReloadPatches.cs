using System;
using HarmonyLib;
using UnityEngine;

namespace ZedZone.BetterNestedBags
{
    /// <summary>
    /// 外部容器嵌套穿透补丁：
    /// 打开储物箱、车辆后备箱或地面包进行右键工具选择、装备维修、拆解与弹匣/武器装填时，
    /// 一并扫描这些外部容器内部套着的子背包（使用线程局部可重入工作缓冲）。
    /// </summary>
    [HarmonyPatch(typeof(BasicItemUI), nameof(BasicItemUI.CollectExternalItemSourceInventories),
        typeof(bool))]
    internal static class Patch_BasicItemUI_CollectExternalItemSourceInventories
    {
        [HarmonyPostfix]
        private static void Postfix(Il2CppSystem.Collections.Generic.List<InventoryData> __result)
        {
            if (Plugin.IncludeNearbyContainerNestedBags == null || !Plugin.IncludeNearbyContainerNestedBags.Value)
                return;
            if (__result == null) return;
            int count = __result.Count;
            if (count == 0) return;

            var scratch = NestedBagCore.RentScratch();
            try
            {
                var visited = scratch.Visited;
                var seeds = scratch.ListA;
                var nested = scratch.ListB;

                for (int i = 0; i < count; i++)
                {
                    var inv = __result[i];
                    if (inv == null) continue;
                    IntPtr p = NestedBagCore.Ptr(inv);
                    if (p != IntPtr.Zero) visited.Add(p);
                    seeds.Add(inv);
                }

                NestedBagCore.CollectDescendantInventoriesInto(seeds, visited, nested);
                for (int i = 0; i < nested.Count; i++)
                    __result.Add(nested[i]);
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("external_nested", ex);
            }
            finally
            {
                NestedBagCore.ReturnScratch(scratch);
            }
        }
    }

    /// <summary>
    /// 修复满包时从套包子包、容器或衣裤口袋右键（或 Shift+左键）快捷拿取吞物品的问题：
    /// 原版 BasicItemUI.TakeItemToPlayerFromSource 会先从源容器移除物品，再以 dropOnFail=true
    /// 放给角色；满包时货币会被 DropItem 直接销毁，普通物品会静默掉到脚下，食物/工具分组（xN）
    /// 还会因返回值恒为 true 而整组连续移出丢弃。
    /// 此处改为 dropOnFail=false，失败或部分堆叠后将剩余物品无损放回原容器原坐标，并返回 false
    /// 立即中止分组循环。使用 Priority.Low 保证 BetterInventory 等模组在 Priority.High 设置的
    /// 源容器排除作用域先于本补丁生效。
    /// </summary>
    [HarmonyPatch(typeof(BasicItemUI), nameof(BasicItemUI.TakeItemToPlayerFromSource))]
    internal static class Patch_BasicItemUI_TakeItemToPlayerFromSource_Safe
    {
        private const float CountEpsilon = 0.0001f;

        [HarmonyPrefix]
        [HarmonyPriority(Priority.Low)]
        private static bool Prefix(BasicItemUI __instance, ref bool __result)
        {
            if (Plugin.Enabled != null && !Plugin.Enabled.Value)
                return true;
            if (__instance == null)
                return true;

            var sourcePanel = __instance.inventoryPanel;
            if (sourcePanel == null)
                return true;

            // 地面附近物品栏保持原版拾取与多人防抢占流程
            if (sourcePanel.TryCast<NearbyItemInventoryPanel>() != null)
                return true;

            var sourceInv = sourcePanel.inventoryData;
            var item = __instance.itemdata;
            if (sourceInv == null || item == null)
                return true;

            var gc = NestedBagCore.GetGameController();
            var player = gc != null ? gc.playerCharacter : null;
            if (gc == null || player == null)
                return true;

            Vector2Int origCoord = item.inventoryCoordinate;
            bool origRotate = item.rotateFlag;
            float origCount = item.itemNumberFloat;
            bool removedFromSource = false;

            try
            {
                bool showNotice = true;
                if (__instance.isGroundGroup)
                {
                    var group = __instance.foodGroupMembers;
                    showNotice = group != null && group.Count > 0 && NestedBagCore.Same(group[0], item);
                }

                // 先以 executeOnChange=false 摘除，避免满包回退时误触面板刷新和联机共享容器脏标记
                if (!sourceInv.RemoveItem(item, false))
                {
                    __result = true;
                    return false;
                }
                removedFromSource = true;

                bool added = gc.TryAddItemToCharacter(player, item, showNotice, false);
                bool fullyConsumed = !added && origCount > CountEpsilon && item.itemNumberFloat <= CountEpsilon;
                if (added || fullyConsumed)
                {
                    sourceInv.RefreshOccupyData();
                    sourceInv.RefreshTotalItemWeight();
                    sourceInv.onChangeAction?.Invoke(sourceInv);
                    sourceInv.onRemoveItemAction?.Invoke(item);
                    NestedBagCore.RefreshCarriedWeights(player.characterData);
                    __result = true;
                    return false;
                }

                // 满包失败或仅部分合并进角色现有堆叠：把剩余物品原坐标无损放回源容器
                bool partiallyMoved = origCount > CountEpsilon && item.itemNumberFloat < origCount - CountEpsilon;
                RestoreItemToSource(sourceInv, item, origCoord, origRotate);
                removedFromSource = false;

                if (partiallyMoved)
                {
                    sourceInv.RefreshTotalItemWeight();
                    sourceInv.onChangeAction?.Invoke(sourceInv);
                    sourcePanel.Refresh();
                    gc.RefreshInventoryPanels();
                    NestedBagCore.RefreshCarriedWeights(player.characterData);
                }

                // 返回 false 使 ForEachFoodGroupMember 立即停止，防止同格分组剩余成员继续被弹出
                __result = false;
                return false;
            }
            catch (Exception ex)
            {
                if (removedFromSource)
                {
                    try
                    {
                        RestoreItemToSource(sourceInv, item, origCoord, origRotate);
                    }
                    catch
                    {
                    }
                    Plugin.LogOnce("safe_quick_take", ex);
                    __result = false;
                    return false;
                }

                Plugin.LogOnce("safe_quick_take", ex);
                return true;
            }
        }

        private static void RestoreItemToSource(
            InventoryData sourceInv,
            ItemData item,
            Vector2Int origCoord,
            bool origRotate)
        {
            item.inventoryCoordinate = origCoord;
            item.rotateFlag = origRotate;

            if (!ContainsByPtr(sourceInv.itemList, item))
            {
                int leftOver = sourceInv.AddItem(item, false);
                if (leftOver > 0 && !ContainsByPtr(sourceInv.itemList, item))
                {
                    sourceInv.itemList?.Add(item);
                    sourceInv.RefreshOccupyData();
                }
            }
            else
            {
                sourceInv.RefreshOccupyData();
            }
        }

        private static bool ContainsByPtr(Il2CppSystem.Collections.Generic.List<ItemData> list, ItemData target)
        {
            if (list == null || target == null) return false;
            IntPtr targetPtr = NestedBagCore.Ptr(target);
            if (targetPtr == IntPtr.Zero) return false;

            int count = list.Count;
            for (int i = 0; i < count; i++)
            {
                if (NestedBagCore.Ptr(list[i]) == targetPtr)
                    return true;
            }
            return false;
        }
    }
}
