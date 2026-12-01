using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using UnityEngine;

namespace ZedZone.BetterNestedBags
{
    /// <summary>
    /// 多层嵌套背包核心遍历与事件失效缓存：
    /// 1. 按帧缓存本地玩家及其 CharacterData 原生指针，以单次 IntPtr 比对秒筛全图 AI/NPC 与非玩家容器；
    /// 2. 维护事件与版本驱动的随身套包树缓存（仅在背包增删、换装、布局还原或切角时原地复用缓冲区重建），
    ///    同时为扣料/交易/归属校验提供不污染长寿命缓存的实时快照遍历，确保与第三方库存模组安全共存。
    /// </summary>
    internal static class NestedBagCore
    {
        private static readonly IReadOnlyList<InventoryData> EmptyInventories = Array.Empty<InventoryData>();

        // 保持当前 GameController 强引用，避免弱引用包装池抖动
        private static GameController s_cachedGameController;
        private static IntPtr s_cachedGameControllerPtr;

        // 按帧缓存本地玩家引用与原生指针（未就绪时不锁死本帧，允许后续调用重试）
        private static int s_playerCacheFrame = -1;
        private static HumanCharacterController s_cachedPlayer;
        private static IntPtr s_cachedPlayerPtr;
        private static CharacterData s_cachedPlayerCd;
        private static IntPtr s_cachedPlayerCdPtr;

        // 库存拓扑与外部箱包版本号（用于缓存失效与制作预览防过期）
        private static int s_topologyVersion = 1;
        private static int s_externalBagVersion = 1;

        // 事件失效的本地玩家随身套包树缓存（全静态缓冲区原地复用，热路径零托管分配）
        private static IntPtr s_bagCacheCdPtr;
        private static IntPtr s_bagCacheMainInvPtr;
        private static int s_bagCacheMaxDepth = -1;
        private static bool s_bagCacheDirty = true;
        private static float s_bagCacheLastBuildTime = -100f;
        private static readonly HashSet<IntPtr> s_surfacePtrs = new HashSet<IntPtr>(8);
        private static readonly HashSet<IntPtr> s_allCarriedPtrs = new HashSet<IntPtr>(32);
        private static readonly List<InventoryData> s_allCarried = new List<InventoryData>(32);
        private static readonly List<InventoryData> s_extraNested = new List<InventoryData>(24);
        private static readonly Queue<(InventoryData inv, int depth)> s_bfsQueue = new Queue<(InventoryData inv, int depth)>(32);

        /// <summary>
        /// 线程局部、支持同步重入的工作缓冲池：常态零分配，嵌套/重入时自动分配隔离实例。
        /// </summary>
        internal sealed class WorkScratch
        {
            internal readonly HashSet<IntPtr> Visited = new HashSet<IntPtr>(64);
            internal readonly HashSet<IntPtr> SecondaryVisited = new HashSet<IntPtr>(64);
            internal readonly HashSet<IntPtr> Seen = new HashSet<IntPtr>(64);
            internal readonly List<InventoryData> ListA = new List<InventoryData>(32);
            internal readonly List<InventoryData> ListB = new List<InventoryData>(32);
            internal readonly List<InventoryData> ListC = new List<InventoryData>(32);
            internal readonly Queue<(InventoryData inv, int depth)> Queue = new Queue<(InventoryData inv, int depth)>(32);
            internal bool InUse;
        }

        [ThreadStatic]
        private static WorkScratch s_threadScratch;

        internal static WorkScratch RentScratch()
        {
            var scratch = s_threadScratch ??= new WorkScratch();
            if (scratch.InUse)
                return new WorkScratch();
            scratch.InUse = true;
            return scratch;
        }

        internal static void ReturnScratch(WorkScratch scratch)
        {
            if (scratch == null) return;
            scratch.Visited.Clear();
            scratch.SecondaryVisited.Clear();
            scratch.Seen.Clear();
            scratch.ListA.Clear();
            scratch.ListB.Clear();
            scratch.ListC.Clear();
            scratch.Queue.Clear();
            scratch.InUse = false;
        }

        internal static int TopologyVersion => s_topologyVersion;
        internal static int ExternalBagVersion => s_externalBagVersion;

        internal static int EffectiveMaxDepth =>
            Plugin.MaxNestDepth != null ? Math.Clamp(Plugin.MaxNestDepth.Value, 1, 32) : 12;

        internal static IntPtr Ptr(Il2CppObjectBase obj)
        {
            return obj == null ? IntPtr.Zero : IL2CPP.Il2CppObjectBaseToPtr(obj);
        }

        internal static bool Same(Il2CppObjectBase a, Il2CppObjectBase b)
        {
            IntPtr pa = Ptr(a);
            return pa != IntPtr.Zero && pa == Ptr(b);
        }

        internal static GameController GetGameController()
        {
            var gc = GameController.instance;
            IntPtr ptr = Ptr(gc);
            if (ptr != s_cachedGameControllerPtr)
            {
                s_cachedGameControllerPtr = ptr;
                s_cachedGameController = gc;
                s_playerCacheFrame = -1;
            }
            return s_cachedGameController;
        }

        private static void EnsurePlayerCacheForFrame()
        {
            int frame = Time.frameCount;
            if (frame == s_playerCacheFrame && s_cachedPlayerPtr != IntPtr.Zero && s_cachedPlayerCdPtr != IntPtr.Zero)
                return;

            var gc = GetGameController();
            var player = gc != null ? gc.playerCharacter : null;
            if (player == null)
            {
                if (s_cachedPlayerPtr != IntPtr.Zero || s_bagCacheCdPtr != IntPtr.Zero)
                    ClearPlayerCachesOnly();
                return;
            }

            IntPtr pPtr = Ptr(player);
            if (pPtr != s_cachedPlayerPtr)
            {
                s_cachedPlayer = player;
                s_cachedPlayerPtr = pPtr;
            }

            var cd = player.characterData;
            IntPtr cdPtr = Ptr(cd);
            if (cdPtr != s_cachedPlayerCdPtr)
            {
                s_cachedPlayerCd = cd;
                s_cachedPlayerCdPtr = cdPtr;
                InvalidatePlayerBagCache();
            }

            // 仅在玩家与角色数据均已就绪后锁定本帧缓存，避免首帧早期查询把未就绪空态锁满整帧
            if (pPtr != IntPtr.Zero && cdPtr != IntPtr.Zero)
                s_playerCacheFrame = frame;
        }

        private static void ClearPlayerCachesOnly()
        {
            s_playerCacheFrame = -1;
            s_cachedPlayer = null;
            s_cachedPlayerPtr = IntPtr.Zero;
            s_cachedPlayerCd = null;
            s_cachedPlayerCdPtr = IntPtr.Zero;
            s_bagCacheCdPtr = IntPtr.Zero;
            s_bagCacheMainInvPtr = IntPtr.Zero;
            s_bagCacheMaxDepth = -1;
            s_bagCacheDirty = true;
            unchecked { s_topologyVersion++; }
            s_surfacePtrs.Clear();
            s_allCarriedPtrs.Clear();
            s_allCarried.Clear();
            s_extraNested.Clear();
            s_bfsQueue.Clear();
        }

        internal static void ClearAllCaches()
        {
            s_cachedGameController = null;
            s_cachedGameControllerPtr = IntPtr.Zero;
            ClearPlayerCachesOnly();
            unchecked { s_externalBagVersion++; }
        }

        internal static HumanCharacterController LocalPlayer
        {
            get
            {
                EnsurePlayerCacheForFrame();
                return s_cachedPlayer;
            }
        }

        internal static CharacterData LocalPlayerCharacterData
        {
            get
            {
                EnsurePlayerCacheForFrame();
                return s_cachedPlayerCd;
            }
        }

        internal static bool IsLocalPlayer(BasicCharacterController character)
        {
            if (character == null) return false;
            EnsurePlayerCacheForFrame();
            if (s_cachedPlayerPtr == IntPtr.Zero) return false;
            return Ptr(character) == s_cachedPlayerPtr;
        }

        internal static bool IsLocalPlayerCharacterData(CharacterData cd)
        {
            if (cd == null) return false;
            EnsurePlayerCacheForFrame();
            if (s_cachedPlayerCdPtr == IntPtr.Zero) return false;
            return Ptr(cd) == s_cachedPlayerCdPtr;
        }

        internal static void InvalidatePlayerBagCache()
        {
            s_bagCacheDirty = true;
            unchecked { s_topologyVersion++; }
        }

        internal static void BumpExternalBagVersion()
        {
            unchecked { s_externalBagVersion++; }
        }

        internal static ItemAttr GetAttr(int itemId)
        {
            var mgr = ItemManager.instance;
            if (mgr == null || itemId < 0) return null;
            return mgr.FindItemAttrById(itemId) ?? mgr.GetItemAttrById(itemId);
        }

        internal static bool HasItems(InventoryData inv)
        {
            if (inv == null) return false;
            var items = inv.itemList;
            return items != null && items.Count > 0;
        }

        private static void EnsurePlayerBagCache(CharacterData cd, bool allowTtlRefresh)
        {
            if (cd == null) return;

            IntPtr cdPtr = Ptr(cd);
            if (cdPtr == IntPtr.Zero) return;

            IntPtr mainInvPtr = Ptr(cd.inventoryData);
            int maxDepth = EffectiveMaxDepth;
            float now = Time.unscaledTime;

            bool needRebuild =
                s_bagCacheDirty ||
                cdPtr != s_bagCacheCdPtr ||
                mainInvPtr != s_bagCacheMainInvPtr ||
                maxDepth != s_bagCacheMaxDepth ||
                (allowTtlRefresh && (now - s_bagCacheLastBuildTime) >= 1.0f);

            if (!needRebuild) return;

            RebuildPlayerBagCache(cd, cdPtr, mainInvPtr, maxDepth, now);
        }

        private static void RebuildPlayerBagCache(CharacterData cd, IntPtr cdPtr, IntPtr mainInvPtr, int maxDepth, float now)
        {
            s_surfacePtrs.Clear();
            s_allCarriedPtrs.Clear();
            s_allCarried.Clear();
            s_extraNested.Clear();
            s_bfsQueue.Clear();

            CollectPlayerCarriedTree(cd, maxDepth, s_surfacePtrs, s_allCarriedPtrs, s_allCarried, s_extraNested, s_bfsQueue);

            s_bagCacheCdPtr = cdPtr;
            s_bagCacheMainInvPtr = mainInvPtr;
            s_bagCacheMaxDepth = maxDepth;
            s_bagCacheLastBuildTime = now;
            s_bagCacheDirty = false;
        }

        /// <summary>
        /// 从真实装备根节点（主背包、上下衣口袋及其他穿戴装备容器）按严格深度上限 BFS 展开全部随身容器。
        /// 不依赖原生递归展开的 GetCarriedInventoryList，从而零原生列表分配且严格遵守 MaxNestDepth。
        /// </summary>
        private static void CollectPlayerCarriedTree(
            CharacterData cd,
            int maxDepth,
            HashSet<IntPtr> surfacePtrs,
            HashSet<IntPtr> allPtrs,
            List<InventoryData> allCarried,
            List<InventoryData> extraNested,
            Queue<(InventoryData inv, int depth)> queue)
        {
            void AddRoot(InventoryData inv, bool isSurface)
            {
                if (inv == null) return;
                IntPtr p = Ptr(inv);
                if (p == IntPtr.Zero) return;
                if (isSurface)
                    surfacePtrs.Add(p);
                if (allPtrs.Add(p))
                {
                    allCarried.Add(inv);
                    queue.Enqueue((inv, 0));
                }
            }

            void AddEquipItem(ItemData item, bool isSurface)
            {
                if (item != null && item.inventoryData != null)
                    AddRoot(item.inventoryData, isSurface);
            }

            void AddEquipList(Il2CppSystem.Collections.Generic.List<ItemData> list, bool isSurface)
            {
                if (list == null) return;
                int count = list.Count;
                for (int i = 0; i < count; i++)
                    AddEquipItem(list[i], isSurface);
            }

            // 1. 表层三处根容器（主背包、上衣口袋、裤子口袋）
            AddRoot(cd.inventoryData, isSurface: true);
            var eq = cd.characterEquipmentData;
            if (eq != null)
            {
                AddEquipList(eq.torseItemList, isSurface: true);
                AddEquipList(eq.legItemList, isSurface: true);

                // 2. 其他穿戴装备自带的根容器（不在原版表层三处查询范围内，记为非表层但深度 0）
                AddEquipItem(eq.backpackItemData, isSurface: false);
                AddEquipItem(eq.torseItemData, isSurface: false);
                AddEquipItem(eq.legItemData, isSurface: false);
                AddEquipItem(eq.hatItemData, isSurface: false);
                AddEquipItem(eq.faceMaskItemData, isSurface: false);
                AddEquipItem(eq.feetItemData, isSurface: false);
                AddEquipItem(eq.cloakItemData, isSurface: false);
                AddEquipItem(eq.exoskeletonItemData, isSurface: false);
                AddEquipItem(eq.thrusterItemData, isSurface: false);
                AddEquipItem(eq.shieldItemData, isSurface: false);
                AddEquipItem(eq.headDecorationItemData, isSurface: false);
                AddEquipItem(eq.specialEquipmentItemData, isSurface: false);
                AddEquipItem(eq.lightingToolItemData, isSurface: false);
                AddEquipItem(eq.throwableItemData, isSurface: false);

                var handhelds = eq.handheldDeviceItemDataAry;
                if (handhelds != null)
                {
                    int hCount = handhelds.Length;
                    for (int i = 0; i < hCount; i++)
                        AddEquipItem(handhelds[i], isSurface: false);
                }
            }

            // 3. 严格按 maxDepth 展开多层嵌套子背包
            while (queue.Count > 0)
            {
                var (cur, depth) = queue.Dequeue();
                if (depth >= maxDepth) continue;

                var items = cur.itemList;
                if (items == null) continue;

                int count = items.Count;
                for (int i = 0; i < count; i++)
                {
                    var item = items[i];
                    if (item == null) continue;
                    var subInv = item.inventoryData;
                    if (subInv == null) continue;

                    IntPtr sp = Ptr(subInv);
                    if (sp == IntPtr.Zero || !allPtrs.Add(sp)) continue;

                    allCarried.Add(subInv);
                    queue.Enqueue((subInv, depth + 1));
                }
            }

            // 4. 提取表层三处之外的随身嵌套/额外装备容器
            if (extraNested != null)
            {
                for (int i = 0; i < allCarried.Count; i++)
                {
                    var inv = allCarried[i];
                    IntPtr p = Ptr(inv);
                    if (p != IntPtr.Zero && !surfacePtrs.Contains(p))
                        extraNested.Add(inv);
                }
            }
        }

        /// <summary>
        /// 获取本地玩家表层三处之外的嵌套子背包只读视图（高频查询走缓存 O(1) 零分配）。
        /// </summary>
        internal static IReadOnlyList<InventoryData> GetLocalPlayerExtraNested(CharacterData cd)
        {
            if (!IsLocalPlayerCharacterData(cd)) return EmptyInventories;
            EnsurePlayerBagCache(cd, allowTtlRefresh: true);
            return s_extraNested;
        }

        /// <summary>
        /// 获取本地玩家全部携带容器只读视图（高频查询走缓存 O(1) 零分配）。
        /// </summary>
        internal static IReadOnlyList<InventoryData> GetLocalPlayerAllCarried(CharacterData cd)
        {
            if (!IsLocalPlayerCharacterData(cd)) return EmptyInventories;
            EnsurePlayerBagCache(cd, allowTtlRefresh: true);
            return s_allCarried;
        }

        /// <summary>
        /// 实时扫描本地玩家当前仍挂在身上的嵌套子包并写入 output（不覆写长寿命缓存）：
        /// 用于扣料、交易与归属确认等关键路径，杜绝跨模组直接写 itemList 暂移/移出包带来的过期误判与缓存污染。
        /// </summary>
        internal static void CollectLocalPlayerExtraNestedLive(CharacterData cd, List<InventoryData> output)
        {
            if (output == null || !IsLocalPlayerCharacterData(cd)) return;
            var scratch = RentScratch();
            try
            {
                CollectPlayerCarriedTree(
                    cd,
                    EffectiveMaxDepth,
                    scratch.SecondaryVisited,
                    scratch.Visited,
                    scratch.ListA,
                    output,
                    scratch.Queue);
            }
            finally
            {
                ReturnScratch(scratch);
            }
        }

        /// <summary>
        /// 实时判定指定容器此刻是否仍挂在本地玩家身上（不依赖滞后缓存，不覆写长寿命缓存）。
        /// </summary>
        internal static bool IsOwnedByLocalPlayerLive(CharacterData cd, InventoryData target)
        {
            if (target == null || !IsLocalPlayerCharacterData(cd)) return false;
            IntPtr targetPtr = Ptr(target);
            if (targetPtr == IntPtr.Zero) return false;

            var scratch = RentScratch();
            try
            {
                CollectPlayerCarriedTree(
                    cd,
                    EffectiveMaxDepth,
                    scratch.SecondaryVisited,
                    scratch.Visited,
                    scratch.ListA,
                    null,
                    scratch.Queue);
                return scratch.Visited.Contains(targetPtr);
            }
            finally
            {
                ReturnScratch(scratch);
            }
        }

        /// <summary>
        /// 极速判定某容器是否属于本地玩家（用于全局 InventoryData.AddItem/RemoveItem 等高频入口）：
        /// 单次指针哈希查找，99.9% 的世界箱子/货架/丧尸容器零分配秒退。
        /// </summary>
        internal static bool TryCheckOwnedByLocalPlayerFast(InventoryData target, out bool isNestedOnly)
        {
            isNestedOnly = false;
            if (target == null) return false;

            EnsurePlayerCacheForFrame();
            var cd = s_cachedPlayerCd;
            if (cd == null) return false;

            IntPtr targetPtr = Ptr(target);
            if (targetPtr == IntPtr.Zero) return false;

            EnsurePlayerBagCache(cd, allowTtlRefresh: false);
            if (!s_allCarriedPtrs.Contains(targetPtr))
                return false;

            isNestedOnly = !s_surfacePtrs.Contains(targetPtr);
            return true;
        }

        /// <summary>
        /// 展开给定容器集合内部嵌套的所有子背包并写入 output（使用线程局部可重入队列，不含种子自身，按指针去重）。
        /// </summary>
        internal static void CollectDescendantInventoriesInto(
            IReadOnlyList<InventoryData> seeds,
            HashSet<IntPtr> visited,
            List<InventoryData> output)
        {
            if (seeds == null || seeds.Count == 0 || visited == null || output == null) return;

            var scratch = RentScratch();
            try
            {
                var queue = scratch.Queue;
                for (int i = 0; i < seeds.Count; i++)
                {
                    var seed = seeds[i];
                    if (seed == null) continue;
                    IntPtr p = Ptr(seed);
                    if (p != IntPtr.Zero)
                        visited.Add(p);
                    queue.Enqueue((seed, 0));
                }

                int maxDepth = EffectiveMaxDepth;
                while (queue.Count > 0)
                {
                    var (cur, depth) = queue.Dequeue();
                    if (depth >= maxDepth) continue;

                    var items = cur.itemList;
                    if (items == null) continue;

                    int count = items.Count;
                    for (int i = 0; i < count; i++)
                    {
                        var item = items[i];
                        if (item == null) continue;
                        var subInv = item.inventoryData;
                        if (subInv == null) continue;

                        IntPtr sp = Ptr(subInv);
                        if (sp == IntPtr.Zero || !visited.Add(sp)) continue;

                        output.Add(subInv);
                        queue.Enqueue((subInv, depth + 1));
                    }
                }
            }
            finally
            {
                ReturnScratch(scratch);
            }
        }

        internal static InventoryData FindOwnerInInventories(IReadOnlyList<InventoryData> inventories, ItemData targetItem)
        {
            if (inventories == null || inventories.Count == 0 || targetItem == null) return null;
            IntPtr targetPtr = Ptr(targetItem);
            if (targetPtr == IntPtr.Zero) return null;

            for (int i = 0; i < inventories.Count; i++)
            {
                var inv = inventories[i];
                var items = inv?.itemList;
                if (items == null) continue;

                int count = items.Count;
                for (int j = 0; j < count; j++)
                {
                    if (Ptr(items[j]) == targetPtr)
                        return inv;
                }
            }

            return null;
        }

        internal static InventoryData FindOwnerInAllCarried(CharacterData cd, ItemData targetItem)
        {
            return FindOwnerInInventories(GetLocalPlayerAllCarried(cd), targetItem);
        }

        /// <summary>
        /// 实时在当前仍挂在本地玩家身上的嵌套子包中定位目标物品所属容器。
        /// </summary>
        internal static InventoryData FindOwnerInExtraNestedLive(CharacterData cd, ItemData targetItem)
        {
            if (targetItem == null || !IsLocalPlayerCharacterData(cd)) return null;
            var scratch = RentScratch();
            try
            {
                CollectPlayerCarriedTree(
                    cd,
                    EffectiveMaxDepth,
                    scratch.SecondaryVisited,
                    scratch.Visited,
                    scratch.ListA,
                    scratch.ListB,
                    scratch.Queue);
                return FindOwnerInInventories(scratch.ListB, targetItem);
            }
            finally
            {
                ReturnScratch(scratch);
            }
        }

        /// <summary>
        /// 直接从当前仍挂在本地玩家身上的表层之外嵌套子包中移除指定物品实例并刷新格位与总负重。
        /// </summary>
        internal static bool TryRemoveFromExtraNestedLive(CharacterData cd, ItemData targetItem, bool executeOnChange)
        {
            if (targetItem == null || !IsLocalPlayerCharacterData(cd)) return false;
            var ownerInv = FindOwnerInExtraNestedLive(cd, targetItem);
            if (ownerInv == null) return false;

            bool isBag = targetItem.inventoryData != null;
            bool removed = ownerInv.RemoveItem(targetItem, executeOnChange);
            if (!removed) return false;

            if (isBag)
            {
                InvalidatePlayerBagCache();
                BumpExternalBagVersion();
            }

            ownerInv.RefreshOccupyData();
            ownerInv.RefreshTotalItemWeight();
            RefreshCarriedWeights(cd);
            return true;
        }

        /// <summary>
        /// 扣除或移除嵌套子包物品后，同步刷新角色表层容器的递归负重缓存。
        /// </summary>
        internal static void RefreshCarriedWeights(CharacterData cd)
        {
            if (cd == null) return;
            try
            {
                cd.inventoryData?.RefreshTotalItemWeight();
                var eq = cd.characterEquipmentData;
                if (eq != null)
                {
                    RefreshClothWeights(eq.torseItemList);
                    RefreshClothWeights(eq.legItemList);
                }
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("refresh_weights", ex);
            }
        }

        /// <summary>
        /// 将追加列表按 IL2CPP 指针去重合并到目标列表；仅在首次真正发现非空追加项时才租借线程局部去重集合。
        /// </summary>
        internal static void AppendUniqueItemsLazy(
            Il2CppSystem.Collections.Generic.List<ItemData> target,
            Il2CppSystem.Collections.Generic.List<ItemData> addition,
            ref WorkScratch rentedScratch,
            ref HashSet<IntPtr> seenPtrs)
        {
            if (target == null || addition == null) return;
            int addCount = addition.Count;
            if (addCount == 0) return;

            if (seenPtrs == null)
            {
                rentedScratch ??= RentScratch();
                seenPtrs = rentedScratch.Seen;
                seenPtrs.Clear();

                int existingCount = target.Count;
                for (int i = 0; i < existingCount; i++)
                {
                    IntPtr ep = Ptr(target[i]);
                    if (ep != IntPtr.Zero)
                        seenPtrs.Add(ep);
                }
            }

            for (int i = 0; i < addCount; i++)
            {
                var item = addition[i];
                IntPtr p = Ptr(item);
                if (p != IntPtr.Zero && seenPtrs.Add(p))
                    target.Add(item);
            }
        }

        internal static void ReleaseSeenScratch(ref WorkScratch rentedScratch, ref HashSet<IntPtr> seenPtrs)
        {
            seenPtrs = null;
            if (rentedScratch == null) return;
            ReturnScratch(rentedScratch);
            rentedScratch = null;
        }

        private static void RefreshClothWeights(Il2CppSystem.Collections.Generic.List<ItemData> clothList)
        {
            if (clothList == null) return;
            int count = clothList.Count;
            for (int i = 0; i < count; i++)
            {
                var cloth = clothList[i];
                cloth?.inventoryData?.RefreshTotalItemWeight();
            }
        }
    }
}
