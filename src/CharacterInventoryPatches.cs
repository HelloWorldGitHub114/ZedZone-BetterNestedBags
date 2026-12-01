using System;
using System.Collections.Generic;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;

namespace ZedZone.BetterNestedBags
{
    /// <summary>
    /// 本地玩家角色底层查询与扣料递归补丁：
    /// 1. 全部入口先经单指针快筛限定本地玩家（完全零干扰全图 AI/NPC），高频只读查询走事件失效缓存 O(1) 补齐；
    /// 2. 归属确认、物品定位与扣料路径均采用实时拓扑快照校验，确保已移出或被跨模组暂移的背包不会被误算；
    /// 3. 全面覆盖单件增删、批量移除、布局恢复与穿脱装备/背包等库存变更入口，保持拓扑版本号与快捷栏订阅同步。
    /// </summary>
    internal static class CharacterRecursionGuard
    {
        [ThreadStatic]
        internal static int RemoveItemsDepth;

        [ThreadStatic]
        internal static int AddItemSyncDepth;

        internal static bool IsEnabled =>
            Plugin.EnableCharacterRecursion != null && Plugin.EnableCharacterRecursion.Value;

        internal static void NotifyLocalBagTopologyChanged()
        {
            NestedBagCore.InvalidatePlayerBagCache();
            if (Plugin.EnableNestedHotbar == null || !Plugin.EnableNestedHotbar.Value) return;
            var sp = ShortcutPanel._instance;
            var player = NestedBagCore.LocalPlayer;
            if (sp != null && player != null)
                HotbarNestedHelper.SyncPanelSubscriptions(sp, player);
        }

        internal static bool TouchesLocalPlayer(Il2CppSystem.Collections.Generic.List<InventoryData> inventories)
        {
            if (inventories == null) return false;
            int count = inventories.Count;
            for (int i = 0; i < count; i++)
            {
                if (NestedBagCore.TryCheckOwnedByLocalPlayerFast(inventories[i], out _))
                    return true;
            }
            return false;
        }

        internal static bool ContainsAnyBag(Il2CppSystem.Collections.Generic.List<ItemData> items)
        {
            if (items == null) return false;
            int count = items.Count;
            for (int i = 0; i < count; i++)
            {
                var item = items[i];
                if (item != null && item.inventoryData != null)
                    return true;
            }
            return false;
        }
    }

    /// <summary>
    /// 统计本地玩家持有某物品的总数量（直接惠及 HasItem、建造校验、体素建造 VoxelWallet、维修锤 CanAfford 与任务统计）。
    /// </summary>
    [HarmonyPatch(typeof(BasicCharacterController), nameof(BasicCharacterController.GetTotalItemNumberByID),
        typeof(int))]
    internal static class Patch_BasicCharacterController_GetTotalItemNumberByID
    {
        [HarmonyPostfix]
        private static void Postfix(BasicCharacterController __instance, int m_itemID, ref float __result)
        {
            if (!CharacterRecursionGuard.IsEnabled || m_itemID < 0) return;

            try
            {
                if (!NestedBagCore.IsLocalPlayer(__instance)) return;
                var nested = NestedBagCore.GetLocalPlayerExtraNested(NestedBagCore.LocalPlayerCharacterData);
                for (int i = 0; i < nested.Count; i++)
                {
                    var inv = nested[i];
                    if (NestedBagCore.HasItems(inv))
                        __result += inv.GetTotalItemNumberByID(m_itemID);
                }
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("char_total_by_id", ex);
            }
        }
    }

    /// <summary>
    /// 按物品 ID 收集本地玩家所有匹配物品（直接惠及散弹/子弹换弹 GetAmmosInInventory、HUD 弹药总数、投掷与连续部署）。
    /// </summary>
    [HarmonyPatch(typeof(BasicCharacterController), nameof(BasicCharacterController.GetAllItemListById),
        typeof(CharacterData), typeof(int))]
    internal static class Patch_BasicCharacterController_GetAllItemListById_Return
    {
        [HarmonyPostfix]
        private static void Postfix(
            CharacterData m_characterData,
            int m_itemID,
            Il2CppSystem.Collections.Generic.List<ItemData> __result)
        {
            if (!CharacterRecursionGuard.IsEnabled || __result == null || m_itemID < 0) return;

            NestedBagCore.WorkScratch scratch = null;
            HashSet<IntPtr> seen = null;
            try
            {
                var nested = NestedBagCore.GetLocalPlayerExtraNested(m_characterData);
                if (nested.Count == 0) return;

                for (int i = 0; i < nested.Count; i++)
                {
                    var inv = nested[i];
                    if (!NestedBagCore.HasItems(inv)) continue;
                    NestedBagCore.AppendUniqueItemsLazy(__result, inv.GetItemListById(m_itemID), ref scratch, ref seen);
                }
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("char_all_by_id_ret", ex);
            }
            finally
            {
                NestedBagCore.ReleaseSeenScratch(ref scratch, ref seen);
            }
        }
    }

    /// <summary>
    /// 按物品 ID 收集到已有列表的重载版本。
    /// </summary>
    [HarmonyPatch(typeof(BasicCharacterController), nameof(BasicCharacterController.GetAllItemListById),
        typeof(CharacterData), typeof(int), typeof(Il2CppSystem.Collections.Generic.List<ItemData>))]
    internal static class Patch_BasicCharacterController_GetAllItemListById_OutList
    {
        [HarmonyPostfix]
        private static void Postfix(
            CharacterData m_characterData,
            int m_itemID,
            Il2CppSystem.Collections.Generic.List<ItemData> results)
        {
            if (!CharacterRecursionGuard.IsEnabled || results == null || m_itemID < 0) return;

            NestedBagCore.WorkScratch scratch = null;
            HashSet<IntPtr> seen = null;
            try
            {
                var nested = NestedBagCore.GetLocalPlayerExtraNested(m_characterData);
                if (nested.Count == 0) return;

                for (int i = 0; i < nested.Count; i++)
                {
                    var inv = nested[i];
                    if (!NestedBagCore.HasItems(inv)) continue;
                    NestedBagCore.AppendUniqueItemsLazy(results, inv.GetItemListById(m_itemID), ref scratch, ref seen);
                }
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("char_all_by_id_out", ex);
            }
            finally
            {
                NestedBagCore.ReleaseSeenScratch(ref scratch, ref seen);
            }
        }
    }

    /// <summary>
    /// 按 ItemType 收集本地玩家物品（直接惠及医疗包扎 AidTreatUtil、弓箭/弩箭换弹与右键按类型选工具）。
    /// </summary>
    [HarmonyPatch(typeof(BasicCharacterController), nameof(BasicCharacterController.GetAllItemListByType),
        typeof(CharacterData), typeof(ItemType))]
    internal static class Patch_BasicCharacterController_GetAllItemListByType
    {
        [HarmonyPostfix]
        private static void Postfix(
            CharacterData m_characterData,
            ItemType m_itemType,
            Il2CppSystem.Collections.Generic.List<ItemData> __result)
        {
            if (!CharacterRecursionGuard.IsEnabled || __result == null) return;

            NestedBagCore.WorkScratch scratch = null;
            HashSet<IntPtr> seen = null;
            try
            {
                var nested = NestedBagCore.GetLocalPlayerExtraNested(m_characterData);
                if (nested.Count == 0) return;

                for (int i = 0; i < nested.Count; i++)
                {
                    var inv = nested[i];
                    if (!NestedBagCore.HasItems(inv)) continue;
                    NestedBagCore.AppendUniqueItemsLazy(__result, inv.GetItemListByType(m_itemType), ref scratch, ref seen);
                }
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("char_all_by_type", ex);
            }
            finally
            {
                NestedBagCore.ReleaseSeenScratch(ref scratch, ref seen);
            }
        }
    }

    /// <summary>
    /// 按功能标签 ItemFeatureType 静态收集本地玩家物品。
    /// </summary>
    [HarmonyPatch(typeof(BasicCharacterController), nameof(BasicCharacterController.GetAllItemListByItemFeature),
        typeof(CharacterData), typeof(ItemFeatureType))]
    internal static class Patch_BasicCharacterController_GetAllItemListByItemFeature
    {
        [HarmonyPostfix]
        private static void Postfix(
            CharacterData m_characterData,
            ItemFeatureType itemFeatureType,
            Il2CppSystem.Collections.Generic.List<ItemData> __result)
        {
            if (!CharacterRecursionGuard.IsEnabled || __result == null) return;

            NestedBagCore.WorkScratch scratch = null;
            HashSet<IntPtr> seen = null;
            try
            {
                var nested = NestedBagCore.GetLocalPlayerExtraNested(m_characterData);
                if (nested.Count == 0) return;

                for (int i = 0; i < nested.Count; i++)
                {
                    var inv = nested[i];
                    if (!NestedBagCore.HasItems(inv)) continue;
                    NestedBagCore.AppendUniqueItemsLazy(__result, inv.GetItemListByFeature(itemFeatureType), ref scratch, ref seen);
                }
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("char_all_by_feature", ex);
            }
            finally
            {
                NestedBagCore.ReleaseSeenScratch(ref scratch, ref seen);
            }
        }
    }

    /// <summary>
    /// 按功能标签实例收集本地玩家物品（直接惠及右键开罐器、打火机、缝纫工具、撬锁/破门工具与拆解工具选择）。
    /// </summary>
    [HarmonyPatch(typeof(BasicCharacterController), nameof(BasicCharacterController.GetItemListByFeature),
        typeof(ItemFeatureType))]
    internal static class Patch_BasicCharacterController_GetItemListByFeature
    {
        [HarmonyPostfix]
        private static void Postfix(
            BasicCharacterController __instance,
            ItemFeatureType m_itemFeatureType,
            Il2CppSystem.Collections.Generic.List<ItemData> __result)
        {
            if (!CharacterRecursionGuard.IsEnabled || __result == null) return;

            NestedBagCore.WorkScratch scratch = null;
            HashSet<IntPtr> seen = null;
            try
            {
                if (!NestedBagCore.IsLocalPlayer(__instance)) return;
                var nested = NestedBagCore.GetLocalPlayerExtraNested(NestedBagCore.LocalPlayerCharacterData);
                if (nested.Count == 0) return;

                for (int i = 0; i < nested.Count; i++)
                {
                    var inv = nested[i];
                    if (!NestedBagCore.HasItems(inv)) continue;
                    NestedBagCore.AppendUniqueItemsLazy(__result, inv.GetItemListByFeature(m_itemFeatureType), ref scratch, ref seen);
                }
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("char_inst_by_feature", ex);
            }
            finally
            {
                NestedBagCore.ReleaseSeenScratch(ref scratch, ref seen);
            }
        }
    }

    /// <summary>
    /// 定位物品所属容器时实时回退搜索本地玩家当前仍携带的套包子包。
    /// </summary>
    [HarmonyPatch(typeof(BasicCharacterController), nameof(BasicCharacterController.FindOwnerInventoryData),
        typeof(CharacterData), typeof(ItemData))]
    internal static class Patch_BasicCharacterController_FindOwnerInventoryData
    {
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Low)]
        private static void Postfix(CharacterData characterData, ItemData m_itemData, ref InventoryData __result)
        {
            if (__result != null || !CharacterRecursionGuard.IsEnabled || m_itemData == null) return;

            try
            {
                if (!NestedBagCore.IsLocalPlayerCharacterData(characterData)) return;
                __result = NestedBagCore.FindOwnerInExtraNestedLive(characterData, m_itemData);
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("char_find_owner", ex);
            }
        }
    }

    /// <summary>
    /// 实时校验目标容器此刻是否仍挂在本地玩家随身容器树中，防止已移走的包被误判为玩家持有。
    /// </summary>
    [HarmonyPatch(typeof(BasicCharacterController), nameof(BasicCharacterController.IsCharacterOwnedInventory),
        typeof(CharacterData), typeof(InventoryData))]
    internal static class Patch_BasicCharacterController_IsCharacterOwnedInventory
    {
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Low)]
        private static void Postfix(CharacterData m_characterData, InventoryData m_inventoryData, ref bool __result)
        {
            if (__result || !CharacterRecursionGuard.IsEnabled || m_inventoryData == null) return;

            try
            {
                if (!NestedBagCore.IsLocalPlayerCharacterData(m_characterData)) return;
                if (NestedBagCore.IsOwnedByLocalPlayerLive(m_characterData, m_inventoryData))
                    __result = true;
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("char_is_owned_inv", ex);
            }
        }
    }

    /// <summary>
    /// 从本地玩家身上移除指定物品实例（静态重载），表层未命中时实时定位当前仍携带的套包子包移除并刷新总负重。
    /// </summary>
    [HarmonyPatch(typeof(BasicCharacterController), nameof(BasicCharacterController.RemoveItemFromCharacter),
        typeof(CharacterData), typeof(ItemData), typeof(bool))]
    internal static class Patch_BasicCharacterController_RemoveItemFromCharacter_Static
    {
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Low)]
        private static void Postfix(
            CharacterData characterData,
            ItemData m_itemData,
            bool m_executeOnChange,
            ref bool __result)
        {
            if (!CharacterRecursionGuard.IsEnabled || m_itemData == null) return;

            try
            {
                if (!NestedBagCore.IsLocalPlayerCharacterData(characterData)) return;

                if (__result)
                {
                    if (m_itemData.inventoryData != null)
                    {
                        NestedBagCore.BumpExternalBagVersion();
                        CharacterRecursionGuard.NotifyLocalBagTopologyChanged();
                    }
                    return;
                }

                if (NestedBagCore.TryRemoveFromExtraNestedLive(characterData, m_itemData, m_executeOnChange))
                {
                    __result = true;
                    if (m_itemData.inventoryData != null)
                        CharacterRecursionGuard.NotifyLocalBagTopologyChanged();
                }
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("char_remove_static", ex);
            }
        }
    }

    /// <summary>
    /// 从本地玩家身上移除指定物品实例（实例重载），表层未命中时实时定位当前仍携带的套包子包移除并刷新总负重。
    /// </summary>
    [HarmonyPatch(typeof(BasicCharacterController), nameof(BasicCharacterController.RemoveItemFromCharacter),
        typeof(ItemData))]
    internal static class Patch_BasicCharacterController_RemoveItemFromCharacter_Instance
    {
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Low)]
        private static void Postfix(BasicCharacterController __instance, ItemData itemData, ref bool __result)
        {
            if (!CharacterRecursionGuard.IsEnabled || itemData == null) return;

            try
            {
                if (!NestedBagCore.IsLocalPlayer(__instance)) return;

                if (__result)
                {
                    if (itemData.inventoryData != null)
                    {
                        NestedBagCore.BumpExternalBagVersion();
                        CharacterRecursionGuard.NotifyLocalBagTopologyChanged();
                    }
                    return;
                }

                var cd = NestedBagCore.LocalPlayerCharacterData;
                if (cd != null && NestedBagCore.TryRemoveFromExtraNestedLive(cd, itemData, true))
                {
                    __result = true;
                    if (itemData.inventoryData != null)
                        CharacterRecursionGuard.NotifyLocalBagTopologyChanged();
                }
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("char_remove_instance", ex);
            }
        }
    }

    /// <summary>
    /// 按物品 ID 与数量批量扣料（覆盖建造、体素建造、维修与任务消耗）：
    /// 使用实时租借快照列表补扣差额，防止同步回调重建缓存导致遍历异常或扣除已移走的背包。
    /// </summary>
    [HarmonyPatch(typeof(BasicCharacterController), nameof(BasicCharacterController.RemoveItemsFromCharacter),
        typeof(int), typeof(float))]
    internal static class Patch_BasicCharacterController_RemoveItemsFromCharacter
    {
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Low)]
        private static void Postfix(
            BasicCharacterController __instance,
            int itemId,
            float itemNumber,
            ref Il2CppSystem.Collections.Generic.List<ItemData> __result)
        {
            if (!CharacterRecursionGuard.IsEnabled || itemId < 0 || itemNumber <= 0f) return;
            if (CharacterRecursionGuard.RemoveItemsDepth > 0) return;

            CharacterRecursionGuard.RemoveItemsDepth++;
            NestedBagCore.WorkScratch scratch = null;
            try
            {
                if (!NestedBagCore.IsLocalPlayer(__instance)) return;
                var cd = NestedBagCore.LocalPlayerCharacterData;
                if (cd == null) return;

                __result ??= new Il2CppSystem.Collections.Generic.List<ItemData>();

                float alreadyRemoved = 0f;
                int resCount = __result.Count;
                for (int i = 0; i < resCount; i++)
                {
                    var removed = __result[i];
                    if (removed != null)
                        alreadyRemoved += removed.itemNumberFloat;
                }

                float remaining = itemNumber - alreadyRemoved;
                if (remaining <= 1e-4f)
                    return;

                scratch = NestedBagCore.RentScratch();
                var nested = scratch.ListC;
                NestedBagCore.CollectLocalPlayerExtraNestedLive(cd, nested);
                if (nested.Count == 0)
                    return;

                bool touchedNested = false;
                for (int i = 0; i < nested.Count && remaining > 1e-4f; i++)
                {
                    var subInv = nested[i];
                    if (!NestedBagCore.HasItems(subInv)) continue;

                    float removedHere = __instance.RemoveItemsFromInventory(subInv, itemId, remaining, __result);
                    if (removedHere > 1e-4f)
                    {
                        touchedNested = true;
                        remaining -= removedHere;
                    }
                }

                if (touchedNested)
                {
                    if (CharacterRecursionGuard.ContainsAnyBag(__result))
                    {
                        NestedBagCore.BumpExternalBagVersion();
                        CharacterRecursionGuard.NotifyLocalBagTopologyChanged();
                    }
                    NestedBagCore.RefreshCarriedWeights(cd);
                    if (Plugin.VerboseLog != null && Plugin.VerboseLog.Value)
                        Plugin.LogVerbose($"RemoveItemsFromCharacter supplemented nested itemId={itemId}, req={itemNumber:0.##}, surface={alreadyRemoved:0.##}, left={Math.Max(0f, remaining):0.##}");
                }
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("char_remove_items", ex);
            }
            finally
            {
                NestedBagCore.ReturnScratch(scratch);
                CharacterRecursionGuard.RemoveItemsDepth--;
            }
        }
    }

    /// <summary>
    /// 物品直接添加进容器时的联动同步：
    /// 1. 仅背包类物品写入外部容器时递增外部版本号，消除制作预览同帧缓存滞后；
    /// 2. 99.9% 非玩家容器单次指针哈希查找后秒退；命中本地玩家容器后同步缓存、快捷栏订阅（无论 executeOnChangeAction）与任务进度。
    /// </summary>
    [HarmonyPatch(typeof(InventoryData), nameof(InventoryData.AddItem),
        typeof(ItemData), typeof(bool))]
    internal static class Patch_InventoryData_AddItem_NestedSync
    {
        [HarmonyPostfix]
        private static void Postfix(
            InventoryData __instance,
            ItemData m_itemData,
            bool executeOnChangeAction,
            int __result)
        {
            if (__result != 0 || __instance == null || m_itemData == null)
                return;
            if (CharacterRecursionGuard.AddItemSyncDepth > 0)
                return;

            bool addedBag = m_itemData.inventoryData != null;
            if (addedBag)
                NestedBagCore.BumpExternalBagVersion();

            // 99.9% 的世界刷箱子/怪物容器在此单次哈希查找后直接秒退（零分配）
            if (!NestedBagCore.TryCheckOwnedByLocalPlayerFast(__instance, out bool isNestedOnly))
                return;

            CharacterRecursionGuard.AddItemSyncDepth++;
            try
            {
                if (addedBag)
                    CharacterRecursionGuard.NotifyLocalBagTopologyChanged();

                if (!executeOnChangeAction)
                    return;

                // 嵌套子包常未标记 isPlayerInventory，此处补触发收集任务检查
                if (isNestedOnly &&
                    !__instance.isPlayerInventory &&
                    Plugin.EnableNestedMissionSync != null &&
                    Plugin.EnableNestedMissionSync.Value)
                {
                    MissionManager.instance?.OnPlayerInventoryAddItem(m_itemData);
                }
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("inv_add_nested_sync", ex);
            }
            finally
            {
                CharacterRecursionGuard.AddItemSyncDepth--;
            }
        }
    }

    /// <summary>
    /// 从容器移出带子包的物品时立即失效对应缓存并撤销该子包的快捷栏订阅；普通非背包物品在首行判空后秒退。
    /// </summary>
    [HarmonyPatch(typeof(InventoryData), nameof(InventoryData.RemoveItem),
        typeof(ItemData), typeof(bool))]
    internal static class Patch_InventoryData_RemoveItem_NestedSync
    {
        [HarmonyPostfix]
        private static void Postfix(
            InventoryData __instance,
            ItemData m_itemData,
            bool __result)
        {
            if (!__result || __instance == null || m_itemData == null || m_itemData.inventoryData == null)
                return;

            NestedBagCore.BumpExternalBagVersion();
            if (NestedBagCore.TryCheckOwnedByLocalPlayerFast(__instance, out _))
                CharacterRecursionGuard.NotifyLocalBagTopologyChanged();
        }
    }

    /// <summary>
    /// 批量移除（直接操作 itemList，不经过单件 RemoveItem）时的拓扑失效补丁。
    /// </summary>
    [HarmonyPatch(typeof(InventoryData), nameof(InventoryData.RemoveItems),
        typeof(int), typeof(float))]
    internal static class Patch_InventoryData_RemoveItems_Instance
    {
        [HarmonyPostfix]
        private static void Postfix(InventoryData __instance, Il2CppSystem.Collections.Generic.List<ItemData> __result)
        {
            if (__instance == null || __result == null || __result.Count == 0) return;
            if (!CharacterRecursionGuard.ContainsAnyBag(__result)) return;

            NestedBagCore.BumpExternalBagVersion();
            if (NestedBagCore.TryCheckOwnedByLocalPlayerFast(__instance, out _))
                CharacterRecursionGuard.NotifyLocalBagTopologyChanged();
        }
    }

    [HarmonyPatch(typeof(InventoryData), nameof(InventoryData.RemoveItems),
        typeof(int), typeof(float), typeof(Il2CppSystem.Collections.Generic.List<InventoryData>))]
    internal static class Patch_InventoryData_RemoveItems_StaticSingle
    {
        [HarmonyPostfix]
        private static void Postfix(
            Il2CppSystem.Collections.Generic.List<InventoryData> inventorys,
            Il2CppSystem.Collections.Generic.List<ItemData> __result)
        {
            if (__result == null || __result.Count == 0) return;
            if (!CharacterRecursionGuard.ContainsAnyBag(__result)) return;

            NestedBagCore.BumpExternalBagVersion();
            if (CharacterRecursionGuard.TouchesLocalPlayer(inventorys))
                CharacterRecursionGuard.NotifyLocalBagTopologyChanged();
        }
    }

    [HarmonyPatch(typeof(InventoryData), nameof(InventoryData.RemoveItems),
        typeof(Il2CppStructArray<int>), typeof(float), typeof(Il2CppSystem.Collections.Generic.List<InventoryData>))]
    internal static class Patch_InventoryData_RemoveItems_StaticMulti
    {
        [HarmonyPostfix]
        private static void Postfix(
            Il2CppSystem.Collections.Generic.List<InventoryData> inventorys,
            Il2CppSystem.Collections.Generic.List<ItemData> __result)
        {
            if (__result == null || __result.Count == 0) return;
            if (!CharacterRecursionGuard.ContainsAnyBag(__result)) return;

            NestedBagCore.BumpExternalBagVersion();
            if (CharacterRecursionGuard.TouchesLocalPlayer(inventorys))
                CharacterRecursionGuard.NotifyLocalBagTopologyChanged();
        }
    }

    [HarmonyPatch(typeof(InventoryData), nameof(InventoryData.RemoveItemsByNumber),
        typeof(int), typeof(float), typeof(Il2CppSystem.Collections.Generic.List<InventoryData>), typeof(Il2CppSystem.Collections.Generic.List<ItemData>))]
    internal static class Patch_InventoryData_RemoveItemsByNumber
    {
        [HarmonyPostfix]
        private static void Postfix(
            Il2CppSystem.Collections.Generic.List<InventoryData> inventorys,
            Il2CppSystem.Collections.Generic.List<ItemData> removedItemList)
        {
            bool hasBag = removedItemList == null || CharacterRecursionGuard.ContainsAnyBag(removedItemList);
            if (!hasBag) return;

            NestedBagCore.BumpExternalBagVersion();
            if (CharacterRecursionGuard.TouchesLocalPlayer(inventorys))
                CharacterRecursionGuard.NotifyLocalBagTopologyChanged();
        }
    }

    /// <summary>
    /// 整理/撤回布局快照直接替换 itemList 时的拓扑失效补丁。
    /// </summary>
    [HarmonyPatch(typeof(InventoryData), nameof(InventoryData.RestoreLayoutSnapshot),
        typeof(InventoryData.LayoutSnapshot))]
    internal static class Patch_InventoryData_RestoreLayoutSnapshot
    {
        [HarmonyPostfix]
        private static void Postfix(InventoryData __instance)
        {
            if (__instance == null) return;
            NestedBagCore.BumpExternalBagVersion();
            if (NestedBagCore.TryCheckOwnedByLocalPlayerFast(__instance, out _))
                CharacterRecursionGuard.NotifyLocalBagTopologyChanged();
        }
    }

    /// <summary>
    /// 穿脱衣物、装备或背包直接改写 CharacterEquipmentData 列表时的拓扑失效补丁。
    /// </summary>
    [HarmonyPatch(typeof(HumanCharacterController), nameof(HumanCharacterController.EquipClothing), typeof(ItemData))]
    internal static class Patch_HumanCharacterController_EquipClothing
    {
        [HarmonyPostfix]
        private static void Postfix(HumanCharacterController __instance)
        {
            if (NestedBagCore.IsLocalPlayer(__instance))
                CharacterRecursionGuard.NotifyLocalBagTopologyChanged();
        }
    }

    [HarmonyPatch(typeof(HumanCharacterController), nameof(HumanCharacterController.OnUnEquipClothing), typeof(int))]
    internal static class Patch_HumanCharacterController_OnUnEquipClothing
    {
        [HarmonyPostfix]
        private static void Postfix(HumanCharacterController __instance)
        {
            if (NestedBagCore.IsLocalPlayer(__instance))
                CharacterRecursionGuard.NotifyLocalBagTopologyChanged();
        }
    }

    [HarmonyPatch(typeof(HumanCharacterController), nameof(HumanCharacterController.UnEquipEquipment), typeof(ItemData))]
    internal static class Patch_HumanCharacterController_UnEquipEquipment1
    {
        [HarmonyPostfix]
        private static void Postfix(HumanCharacterController __instance)
        {
            if (NestedBagCore.IsLocalPlayer(__instance))
                CharacterRecursionGuard.NotifyLocalBagTopologyChanged();
        }
    }

    [HarmonyPatch(typeof(HumanCharacterController), nameof(HumanCharacterController.UnEquipEquipment), typeof(ItemData), typeof(bool))]
    internal static class Patch_HumanCharacterController_UnEquipEquipment2
    {
        [HarmonyPostfix]
        private static void Postfix(HumanCharacterController __instance)
        {
            if (NestedBagCore.IsLocalPlayer(__instance))
                CharacterRecursionGuard.NotifyLocalBagTopologyChanged();
        }
    }

    [HarmonyPatch(typeof(HumanCharacterController), nameof(HumanCharacterController.EquipBackpack), typeof(ItemData))]
    internal static class Patch_HumanCharacterController_EquipBackpack
    {
        [HarmonyPostfix]
        private static void Postfix(HumanCharacterController __instance)
        {
            if (NestedBagCore.IsLocalPlayer(__instance))
                CharacterRecursionGuard.NotifyLocalBagTopologyChanged();
        }
    }

    [HarmonyPatch(typeof(HumanCharacterController), nameof(HumanCharacterController.UnequipBackpack))]
    internal static class Patch_HumanCharacterController_UnequipBackpack
    {
        [HarmonyPostfix]
        private static void Postfix(HumanCharacterController __instance)
        {
            if (NestedBagCore.IsLocalPlayer(__instance))
                CharacterRecursionGuard.NotifyLocalBagTopologyChanged();
        }
    }

    [HarmonyPatch(typeof(HumanCharacterController), nameof(HumanCharacterController.UnequipBackpackKeepItem))]
    internal static class Patch_HumanCharacterController_UnequipBackpackKeepItem
    {
        [HarmonyPostfix]
        private static void Postfix(HumanCharacterController __instance)
        {
            if (NestedBagCore.IsLocalPlayer(__instance))
                CharacterRecursionGuard.NotifyLocalBagTopologyChanged();
        }
    }
}
