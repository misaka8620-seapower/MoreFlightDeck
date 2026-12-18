using System;
using System.Collections.Generic;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// 整备区的"就地换挂载"实现（不销毁重建飞机）。
    ///
    /// 为什么能这么做：飞机是以 Empty 挂载建的，`ObjectBaseLoader.LoadWeaponSystems`
    /// 见到 `_loadoutVariant == "Empty"` 会提前 return（ObjectBaseLoader.cs:2148），
    /// **不建任何武器系统**，所以 `obp._weaponSystems` / 各类型武器表此时是空的。
    ///
    /// 于是整备区可以做：
    ///   · Empty → 任意挂载：把 `_loadoutVariant` 改成目标名，重跑 LoadWeaponSystems。
    ///   · 任意挂载 → Empty / 任意挂载 → 另一个挂载：先 ResetToEmpty（拆掉本 mod 装过的
    ///     全部武器系统），再按第一条装新的。
    ///
    /// ⚠️ 硬约束（源码核对结论）：
    ///   · `_loadoutVariant` 必须在调用**之前**改：WeaponSystemHardpoint 构造时就把
    ///     `obp._loadoutVariant` 快照进 `_loadoutType`，晚了就用不上。
    ///   · `LoadWeaponSystems` **只能对空机调**。对已有真实挂载的对象再调会在
    ///     `_systemsDictionary.Add` 抛 ArgumentException（那几个分支没有重复保护）。
    ///   · `_loadoutFuel` / `_loadoutMass` 在原版里全是 `+=`，必须先回滚再重跑。
    ///   · 子模型没有任何"恢复显示"的原版路径，必须 mod 自己 SetActive。
    ///   · ResetToEmpty 只拆 `_weaponSystems`（挂载相关）。decoy / 传感器 / 电子战等
    ///     由独立 loader 加载，不在其列，不能误删。
    /// </summary>
    internal static class DeckOpsRearm
    {
        /// <summary>把当前挂载换成 entry.LoadoutIndex 指向的挂载。返回是否成功。</summary>
        public static bool Apply(DeckOpsAircraft entry, FlightDeck deck)
        {
            if (entry == null || entry.Vehicle == null) return false;

            var obj = entry.Vehicle;
            var obp = obj._obp;
            if (obp == null) return false;

            // 诊断（用户 2026-10-15）：打出**换装前**机体上可见的模型，用来和"换装后"那一条对比，
            // 看旧挂载的模型到底有没有真的从场景里下去。
            DumpVisibleModels(obj, "换装前");

            var loadout = ResolveLoadout(entry);
            if (loadout == null)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: " + entry.DisplayName + " 整备结束却没有可用挂载，保持原状");
                return false;
            }

            // 目标就是空机 → 只拆不装
            if (IsEmptyName(loadout.Name))
            {
                ResetToEmpty(entry, deck);
                entry.InstalledLoadoutName = "Empty";
                // ★ 换成空机也要**把点数退回去 + 重算可用数**（用户 2026-10-11："挂载应该和原版一样
                //   从弹药库扣除点数并计算能起多少"）—— 原来这条路直接 return，既不退也不刷新。
                ReconcileAmmo(entry, deck, null);
                try { if (deck != null) deck.UpdateLoadoutsAvailability(obp._objectIniName); } catch { /* 非致命 */ }
                FlightDeckOpsDebug.Info("FlightDeckOps: " + entry.DisplayName + " 整备完成：卸空挂载");
                return true;
            }

            var ini = ResolveIni(obp);
            if (ini == null)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: " + entry.DisplayName + " 拿不到机型 ini，无法补挂载");
                return false;
            }

            // 非空机 → 先拆回空机（原版没有"换挂载"路径）
            if (!IsEmptyState(entry, obp))
            {
                ResetToEmpty(entry, deck);
            }

            int wsysBefore = obp._weaponSystems != null ? obp._weaponSystems.Count : 0;

            // ⚠ 原版**从不换挂载**（换挂载是重建整架飞机），所以它没有"清理上一套挂载模型"的代码。
            // 拆回空机时只清了系统表、没销毁那些模型对象 → 尤其挂在**折叠翼父级**（`StationN Parent=`）
            // 下的容器/弹药对象会留在场景里：翼折起来后它们还停在原位 = "导弹飘出两侧"（用户 2026-10-10）。
            // 所以装载前拍快照、装载后取差集，记进 entry，下一轮换挂载/拆空机时销毁。
            var visBefore = SnapshotVisibleObjects(obp);

            // 0) 甲板弹药账目对齐（下单挂载 ↔ 实选挂载）
            ReconcileAmmo(entry, deck, loadout);

            // 1) 把 Empty 藏掉的模型放出来
            RestoreHiddenModels(entry, obp);
            // 1b) 再把"任何变体声明过要藏"的子模型都放出来 —— `RestoreHiddenModels` 只认
            //     出库快照（`obp._subModelsToHide`），而原版外层那条 `..._SubModelsToHide`
            //     只 `SetActive(false)`、**不记账**，快照抓不到它（EA-6B 的干扰吊舱就是这么丢的）
            RestoreAllHidableModels(ini, obp);

            // 2) 回滚挂载带来的油/重量累加
            obp._loadoutFuel = 0f;
            obp._loadoutMass = 0f;

            // 3) 换挂载变体（必须早于 LoadWeaponSystems）
            obp._loadoutVariant = loadout.Name;

            // 4) 复刻 ObjectBaseLoader 外层做的 SubModelsToHide
            HideSubModelsFromIni(ini, obp);

            // 4b) 传感器按变体同步（有些机型的 ECM 吊舱**传感器**是被变体摘掉的，
            //     例如 EA-6B 的 `Empty_SensorsToRemove=5,6,7`）。
            //     ⚠ 必须在拍 `sysBefore` 之前（见下），否则补进来的传感器会被 `init()` 两遍。
            SyncSensors(ini, obp, obj);

            // ⚠ `sysBefore` 必须在**同步完传感器之后**拍：`SyncSensors` 自己会把补上的传感器
            //   `init()` 一次，若在它之前就拍了，后面的 `InitNewSystems` 会从旧下标起**再 init 一遍**
            //   ⇒ `SensorSystemECM.init()` 里那句 `_ecmSystems.Add(this)` 会把同一具 ECM 登记两次。
            int sysBefore = obp._systems != null ? obp._systems.Count : 0;

            // 5)~7) **建挂载/定位全在"机体世界旋转＝单位"下做**（原版那套 world-minus-local 的定位
            //       只在那一刻精确；否则折叠翼上的导弹会偏移一个"父级 Position"——用户 2026-10-10）
            RunWithIdentityRotation(obj, () =>
            {
                // 5) 补武器系统
                ObjectBaseLoader.LoadWeaponSystems(ini, obp, obj);

                // 6) 只对**新增**的 system 调 init()
                InitNewSystems(obp, sysBefore);

                // 7) 新增 system 的碰撞体 → hitbox/舱段映射
                MapColliders(obj, obp, sysBefore);
            });

            // 8) 收尾刷新（顺序照 ObjectsManager.SetFinalSettings / createAircraft）
            // ★ 先把机上**弹药计数重算一遍**（用户 2026-10-15："UI 显示 2 PL-17 + 10 PL10"）：
            //   `WeaponSystem.increaseLoadedAmmoCount()` 是**累加** —— 它同时往机体的
            //   `AmmunitionAmountDictionary` 里 +1（UI 那个数字就读这张表）。而武器系统重建只清各自的
            //   `_loadedAmmunitionCount`，**机体这张表不会自己归零** ⇒ 每整备一次旧挂载的弹数就叠一层。
            //   原版在 `ObjectBase.LoadStateFromFile` / `SceneCreator` 收尾时会调 `UpdateAmmoCount()` 重算覆盖，
            //   mod 这条"就地换挂载"是原版没有的路，必须自己补一次（也必须在 `CaptureInitialAmmunitionLoadout`
            //   **之前**调，否则"初始挂载"快照抓到的还是叠过的数）。
            try { obj.CalculateAmmunitionHorizons(); } catch (Exception e) { FlightDeckOpsDebug.Diag("  horizons: " + e.Message); }
            try { obj.CaptureInitialAmmunitionLoadout(); } catch (Exception e) { FlightDeckOpsDebug.Diag("  ammoLoadout: " + e.Message); }
            try
            {
                obj._initialLoadoutCapabilities = obj.GetLoadoutCapabilities();
                obj._currentLoadoutCapabilities = obj._initialLoadoutCapabilities;
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("  capabilities: " + e.Message); }
            try { obj.SetLevelAttackCapabilities(); } catch (Exception e) { FlightDeckOpsDebug.Diag("  levelAttack: " + e.Message); }
            try { obj.LoadSignalProcessingOffset(); } catch (Exception e) { FlightDeckOpsDebug.Diag("  sigProc: " + e.Message); }

            // 9) 重算油量/航程
            RecomputeFuelRange(entry, obj as Aircraft);

            // 10) 母舰侧弹药可用性
            try { deck?.UpdateLoadoutsAvailability(obp._objectIniName); } catch { /* 非致命 */ }

            entry.InstalledLoadoutName = loadout.Name;
            RecordNewObjects(entry, obp, visBefore);      // 这一套装出来的模型对象记下来，下次换装/拆空机时销毁

            // ★ 换装收尾：上一套挂载被拆时 `PruneAmmoNameTable` 摘掉的弹药名，在"弹药组"字典里
            //   可能还留着孤组 ⇒ UI 建武器菜单时 `getAmmunitionByName` 返回 null ⇒ NRE ⇒ 选不中这架飞机。
            //   这里统一清一遍（用户 2026-10-15）。
            PruneStaleAmmunitionGroups(obj);

            // 诊断（用户 2026-10-15）：换装**后**还剩哪些可见模型 —— 与"换装前"那条对着看，
            // 就能直接看出旧挂载的弹药/挂架是没销毁、还是销毁了但被别的逻辑又放了出来。
            DumpVisibleModels(obj, "换装后");

            int wsysAfter = obp._weaponSystems != null ? obp._weaponSystems.Count : 0;
            FlightDeckOpsDebug.Info("FlightDeckOps: " + entry.DisplayName + " 就地换挂载 " + loadout.Name
                + " 完成（武器系统 " + wsysBefore + " -> " + wsysAfter + "）");
            return true;
        }

        // ------------------------------------------------------------------
        //  拆回空机
        // ------------------------------------------------------------------

        /// <summary>当前实体是否处于"空机"状态。</summary>
        public static bool IsEmptyState(DeckOpsAircraft entry, ObjectBaseParameters obp)
        {
            try
            {
                if (obp != null && obp._weaponSystems != null && obp._weaponSystems.Count > 0) return false;
                return string.IsNullOrEmpty(entry.InstalledLoadoutName)
                       || IsEmptyName(entry.InstalledLoadoutName);
            }
            catch { return true; }
        }

        /// <summary>
        /// 拆掉本 mod 装上去的全部武器系统，回到 Empty 挂载状态。
        /// 前提：出库时是 Empty（`_weaponSystems` 里只有 mod 加的条目）。
        /// </summary>
        public static void ResetToEmpty(DeckOpsAircraft entry, FlightDeck deck)
        {
            var obj = entry != null ? entry.Vehicle : null;
            var obp = obj != null ? obj._obp : null;
            if (obp == null) return;

            try
            {
                // ★ 先记下"**固有装备**（非挂点系统，如机炮/箔条）的实体" —— 这些不随挂载变化，
                //   下面按武器实体扫树时必须跳过，否则整备一次就把机炮/箔条清没了（用户 2026-10-15）。
                var keep = new HashSet<WeaponBase>();
                var keepNames = new HashSet<string>(StringComparer.Ordinal);
                if (obp._weaponSystems != null)
                    for (int si = 0; si < obp._weaponSystems.Count; si++)
                    {
                        var s = obp._weaponSystems[si];
                        if (s == null || s is WeaponSystemHardpoint) continue;
                        // ① 固有装备用的**弹药名**：拆名字时要赦免（否则换装后没人给它们注册回来）
                        var an = s._associatedAmmunitionNames;
                        if (an != null)
                            for (int ai = 0; ai < an.Count; ai++)
                                if (!string.IsNullOrEmpty(an[ai])) keepNames.Add(an[ai]);
                        // ② 固有装备的**实体**：整树扫描时要跳过
                        if (s._containers == null) continue;
                        for (int ci = 0; ci < s._containers.Count; ci++)
                        {
                            var cont = s._containers[ci];
                            if (cont == null || cont._weapons == null) continue;
                            for (int wi = 0; wi < cont._weapons.Count; wi++)
                                if (cont._weapons[wi] != null) keep.Add(cont._weapons[wi]);
                        }
                    }
                _keepAmmoNames = keepNames.Count > 0 ? keepNames : null;

                int removed = 0;
                if (obp._weaponSystems != null && obp._weaponSystems.Count > 0)
                {
                    var snapshot = new List<WeaponSystem>(obp._weaponSystems);
                    for (int i = 0; i < snapshot.Count; i++)
                    {
                        var sys = snapshot[i];
                        if (sys == null) continue;
                        try
                        {
                            // 注意：WeaponSystem 不是 MonoBehaviour，没有 gameObject；
                            // 它的可见性靠挂载段的 SubModelsToHide（由 ReapplyEmptyHiddenModels 处理）。
                            RemoveFromEverywhere(obp, sys);
                            removed++;
                        }
                        catch (Exception e)
                        {
                            FlightDeckOpsDebug.Diag("FlightDeckOps: 拆除系统失败 " + sys._sectionName + ": " + e.Message);
                        }
                    }
                    obp._weaponSystems.Clear();
                }

                // **销毁上一套装出来的模型对象**（容器/弹药；原版从不换挂载，所以它自己不会收）
                DestroyInstalledObjects(entry);

                // ★★ 再把机体上**所有还挂着的武器实体**扫一遍销毁。
                //
                // 为什么必须整树扫（用户 2026-10-15 第二次实测：只调容器 `ClearWeapons()` **无效**）：
                //   飞机挂载（导弹/炸弹）挂点走的是 `WeaponSystemHardpoint`，它有自己的 `_weapons` 列表，
                //   **不经过 `WeaponContainer`** ⇒ 容器的 `ClearWeapons()` 一辆都清不掉。
                //   而 `WeaponBase : ObjectBase : MonoBehaviour`，实体就挂在机体 transform 下面
                //   （`PoolManager.getWeapon(name, type, _baseObject.transform)`）⇒ 直接按类型整树找最保险，
                //   不依赖谁把它记在哪张表里（原版/存档带来的那些正是"没人记账"的）。
                try
                {
                    var strays = obj.GetComponentsInChildren<WeaponBase>(true);
                    int killed = 0;
                    var killedGos = new List<GameObject>();
                    for (int i = 0; i < strays.Length; i++)
                    {
                        var wb = strays[i];
                        if (wb == null) continue;
                        if (keep.Contains(wb)) continue;                        // 固有装备（机炮/箔条…）一律保留
                        var wap = wb._ap;
                        if (wap != null && (wap._type == Ammunition.Type.Chaff || wap._type == Ammunition.Type.Noisemaker))
                            continue;                                           // 类型兜底：干扰弹也是固有的
                        try { killedGos.Add(wb.gameObject); wb.destroyObject(keepInFlightEffectAlive: false, score: false); killed++; }
                        catch (Exception we) { FlightDeckOpsDebug.Diag("FlightDeckOps: 销毁武器实体失败 " + wb.name + ": " + we.Message); }
                    }
                    if (killed > 0)
                        FlightDeckOpsDebug.Info("FlightDeckOps: " + entry.DisplayName + " 销毁机上武器实体 " + killed
                            + " 个（保留固有 " + keep.Count + "）：" + ClassifyNames(killedGos));
                }
                catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 扫武器实体异常: " + e.Message); }

                // 回滚油/质量并重算航程（`_loadoutVariant` 必须先设好，下面按它对齐模型/传感器）
                obp._loadoutFuel = 0f;
                obp._loadoutMass = 0f;
                obp._loadoutVariant = "Empty";

                // 空机变体的"藏哪些子模型 / 摘哪些传感器"按 ini 重新对一遍。
                // 老代码只重放"出库快照"（`ReapplyEmptyHiddenModels`），而快照可能抓不到
                // 原版外层那条 `..._SubModelsToHide`（它只 SetActive(false)、不记账）——
                // EA-6B 的干扰吊舱就这么漏掉的（用户 2026-10-13）。
                var ini = ResolveIni(obp);
                if (ini != null)
                {
                    RestoreAllHidableModels(ini, obp);
                    HideSubModelsFromIni(ini, obp);
                    SyncSensors(ini, obp, obj);
                }
                ReapplyEmptyHiddenModels(entry, obp);

                RecomputeFuelRange(entry, obj as Aircraft);

                entry.InstalledLoadoutName = "Empty";

                try { deck?.UpdateLoadoutsAvailability(obp._objectIniName); } catch { /* 非致命 */ }

                FlightDeckOpsDebug.Info("FlightDeckOps: " + entry.DisplayName + " 拆回空机（移除 " + removed + " 个武器系统）");

                // ★ 拆空机后，凡是"弹药名已被摘掉"的残组一并清掉（空机本来也不该有挂载项）。
                //   否则换装那一刻之后，UI 会为这些孤组建菜单 ⇒ NRE ⇒ 选不中飞机（用户 2026-10-15）。
                // ⚠ **不要**在这里清"弹药组"（用户 2026-10-15："机炮、箔条那些固有的搞没了"）——
                //   走到这一步**所有**系统都已经摘掉了，`PruneStaleAmmunitionGroups` 的判据
                //   （"这个弹药名在弹药名表里还查得到吗"）对**固有装备**（机炮 `wp_cal_30mm`、
                //   箔条 `all_air_chaff_heavy`）也会判成失效 ⇒ 连它们的组一起删掉，弹药菜单里就没了。
                //   清理只放在 `Apply` 换装**收尾**那一步（那时固有系统的弹药已经重新注册，判据才成立）。
                //
                // ⚠ 机上**弹药账**不在这里重算：数量由 `RemoveFromEverywhere` 按各系统的
                //   `_loadedAmmunitionCount` **对称退掉**，不需要（也不能用）`ObjectBase.UpdateAmmoCount()`
                //   —— 那玩意儿会把机炮/箔条的账抹成 0（用户 2026-10-15："有固有了，但是数量是 0"）。
                DumpVisibleModels(obj, "拆空机后");
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: ResetToEmpty 异常: " + e);
            }
            finally { _keepAmmoNames = null; }   // 赦免名单只对本次拆卸有效
        }

        /// <summary>把某个武器系统从 obp 的所有集合里摘干净（含 _systemsDictionary 的键）。</summary>
        /// <summary>拍一张"可见物父节点"下所有子物体的快照（用来做装载前后差集）。</summary>
        private static HashSet<GameObject> SnapshotVisibleObjects(ObjectBaseParameters obp)
        {
            var set = new HashSet<GameObject>();
            try
            {
                var root = obp != null ? obp._visibleObjectsParent : null;
                if (root == null) return set;
                var all = root.GetComponentsInChildren<Transform>(true);
                for (int i = 0; i < all.Length; i++)
                    if (all[i] != null && all[i].gameObject != root) set.Add(all[i].gameObject);
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 快照可见物异常: " + e.Message); }
            return set;
        }

        /// <summary>装载后取差集，把新建出来的模型对象记到机身上。</summary>
        private static void RecordNewObjects(DeckOpsAircraft entry, ObjectBaseParameters obp, HashSet<GameObject> before)
        {
            try
            {
                if (entry == null) return;
                var after = SnapshotVisibleObjects(obp);
                int n = 0;
                foreach (var go in after)
                {
                    if (go == null || before.Contains(go)) continue;
                    entry.InstalledObjects.Add(go);
                    n++;
                }
                if (n > 0) FlightDeckOpsDebug.Diag("FlightDeckOps: " + entry.DisplayName
                    + " 本次挂载生成 " + n + " 个模型对象（换装时会一并销毁）");
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 记录新对象异常: " + e.Message); }
        }

        /// <summary>
        /// 销毁"上一套挂载"生成的模型对象。**必须销毁**：它们多挂在折叠翼等父级下，
        /// 不收的话折叠/展翼后旧导弹会留在原位（用户实测"导弹飘出两侧"）。
        /// </summary>
        private static void DestroyInstalledObjects(DeckOpsAircraft entry)
        {
            if (entry == null || entry.InstalledObjects.Count == 0) return;
            int n = 0;
            for (int i = 0; i < entry.InstalledObjects.Count; i++)
            {
                var go = entry.InstalledObjects[i];
                if (go == null) continue;
                try { UnityEngine.Object.Destroy(go); n++; }
                catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 销毁挂载模型失败 " + go.name + ": " + e.Message); }
            }
            if (n > 0) FlightDeckOpsDebug.Diag("FlightDeckOps: " + entry.DisplayName + " 销毁上一套挂载模型 " + n + " 个："
                + ClassifyNames(entry.InstalledObjects));
            entry.InstalledObjects.Clear();
        }

        /// <summary>
        /// 诊断用：把一批对象**按名字归类**成 `名字×N, 名字×N …`（最多 40 类）。
        /// 用户 2026-10-15："切换挂载，之前挂载的模型没有消失 / 本来只有 2xPL10+4xPL17，生成了 10 个 PL10"
        /// —— 光看"生成/销毁了 N 个"分不清是哪些，这里把**名字**also打出来，一次实测就能对上号。
        /// </summary>
        private static string ClassifyNames(List<GameObject> gos)
        {
            if (gos == null || gos.Count == 0) return "(空)";
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < gos.Count; i++)
            {
                var go = gos[i];
                if (go == null) continue;
                string n = string.IsNullOrEmpty(go.name) ? "?" : go.name;
                counts[n] = counts.TryGetValue(n, out var c) ? c + 1 : 1;
            }
            var parts = new List<string>();
            int shown = 0;
            foreach (var kv in counts)
            {
                if (shown++ >= 40) { parts.Add("…共" + counts.Count + "类"); break; }
                parts.Add(kv.Key + "×" + kv.Value);
            }
            return string.Join(", ", parts);
        }

        /// <summary>诊断用：列出机体 `VisibleObjects` 下**当前可见**的全部模型（按名字归类）。</summary>
        internal static void DumpVisibleModels(ObjectBase obj, string tag)
        {
            try
            {
                var obp = obj != null ? obj._obp : null;
                var root = obp != null ? obp._visibleObjectsParent : null;
                if (root == null)
                {
                    FlightDeckOpsDebug.Diag("FlightDeckOps: [可见模型·" + tag + "] 没有 VisibleObjects 根");
                    return;
                }
                var all = root.GetComponentsInChildren<Transform>(true);
                var kids = new List<GameObject>();
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i] == null) continue;
                    var go = all[i].gameObject;
                    if (go == root) continue;
                    if (!go.activeInHierarchy) continue;
                    kids.Add(go);
                }
                FlightDeckOpsDebug.Diag("FlightDeckOps: [可见模型·" + tag + "] 共 " + kids.Count + " 个："
                    + ClassifyNames(kids));
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: DumpVisibleModels 异常: " + e.Message); }
        }

        /// <summary>
        /// 在"机体世界旋转＝单位"的状态下跑一段（装载/建挂载用）。
        ///
        /// 为什么：原版给武器/弹药定位的算法是
        ///   `zero = 父级世界位置 − 机体世界位置;  localPosition = spawnPosition − zero`
        /// —— 它把**世界**位移当**本地**位移减，只有在机体世界旋转为单位时才精确
        /// （原版就是这么创建飞机的）。我们的飞机停在甲板上、带着航向，
        /// 直接跑就会偏，表现是折叠翼上的导弹"偏移了作为父级的折叠翼的 Position"（用户 2026-10-10）。
        /// 那段算法只用**差值**，所以只需临时摆正**旋转**（位置无关），装完立刻还原；同一帧内看不见。
        /// </summary>
        private static void RunWithIdentityRotation(ObjectBase obj, Action body)
        {
            if (obj == null || obj.transform == null) { body(); return; }
            var tr = obj.transform;
            Quaternion saveRot = tr.rotation;
            try
            {
                tr.rotation = Quaternion.identity;
                // 诊断：这一手只有在"把 world rotation 真正写成单位"时才成立。机体挂在**带缩放/旋转的
                // 父级**（母舰、升降机平台）下面时，Unity 的 `rotation` setter 要反解 `localRotation`，
                // 非等比缩放会解不干净 ⇒ 摆不正 ⇒ 那一趟装的弹药**整体**偏（用户 2026-10-14："偶发的
                // 整体偏差"）。这里把"摆正前后"都记下来，出问题一眼就能对上。
                FlightDeckOpsDebug.Diag("FlightDeckOps: [装载] 机体摆正 前=" + saveRot.eulerAngles.ToString("0.#")
                    + " 后=" + tr.rotation.eulerAngles.ToString("0.#") + "（应为 0,0,0） lossyScale="
                    + tr.lossyScale.ToString("0.####") + " 父级=" + (tr.parent != null ? tr.parent.name : "null"));

                // ★ **停放仰角的修正改成"只修父坐标"**（用户 2026-10-14："你停放考虑了飞机的仰角，但是你
                //   生成弹药却没有考虑" → "能不能给弹药的父坐标也转个同样的角度，这样整备时就不用瞬移了"）。
                //
                //   甲板停放的飞机，那份 `_groundedPitchAngle` 是 `SettleGroundPitch` 写在**子模型**上的
                //   （机体本身是平的），挂点父级因此相对机体转了 R；而原版定位那一句
                //   `zero = 父级世界位置 − 机体世界位置; localPosition = spawnPosition − zero;`
                //   把**世界位移当本地位移**用，父级一歪弹药就偏。
                //
                //   老办法是"装载前把子模型转平、装完转回来"（屏幕上不可见，但确实动了模型）。
                //   现在**一个物体都不动**：把 R 与 pivot 放进静态上下文，
                //   由 `DeckOpsAmmoParentFixPatch`（Postfix `createAmmunitionObjectInstance`）
                //   把那一项补进 `localPosition`。数学上与原版那句完全等价。
                float rel = ChildPitchRel(tr);
                PitchFixActive = Mathf.Abs(rel) >= 0.05f;
                PitchFixRel = rel;
                // 诊断（用户 2026-10-15："整备出的挂载没有考虑机身仰角"）：把量到的相对仰角打出来，
                // 一眼看出是"没量到（rel≈0⇒不修）"还是"量到了但补正没生效"。
                FlightDeckOpsDebug.Diag("FlightDeckOps: [装载] 姿态修正 rel=" + rel.ToString("0.##")
                    + "° 生效=" + PitchFixActive + " 子0=" + (tr.childCount > 0 ? tr.GetChild(0).name : "无"));
                try { body(); }
                finally { PitchFixActive = false; PitchFixRel = 0f; }
            }
            finally
            {
                try { tr.rotation = saveRot; } catch { /* 忽略 */ }
            }
        }

        /// <summary>
        /// 子模型相对机体的**停放仰角**（度）。量法与 <see cref="DeckOpsMove.SettleGroundPitch"/> 完全对称：
        /// `AngleOffAroundAxis(子0.forward, 机体.forward, 机体.right)`。
        /// 机体本身带仰角（升降机上 `SeatOnSlot` 写在 root）时摆正 root 后量出来就是 0 ⇒ 不需要修。
        /// </summary>
        private static float ChildPitchRel(Transform tr)
        {
            try
            {
                if (tr == null || tr.childCount == 0) return 0f;
                float rel = Utils.AngleOffAroundAxis(tr.GetChild(0).forward, tr.forward, tr.right);
                return float.IsNaN(rel) ? 0f : rel;
            }
            catch { return 0f; }
        }

        /* ── 装载期间的"父坐标修正"上下文（见 DeckOpsAmmoParentFixPatch） ── */
        /// <summary>装载弹药期间是否要修"父坐标"。</summary>
        internal static bool PitchFixActive;
        /// <summary>要修的角（度）＝挂点父级相对机体被转过的量（＝ `SettleGroundPitch` 那份停放仰角）。</summary>
        internal static float PitchFixRel;

        /// <summary>"弹药 → 能打它的武器系统"反查表（`ObjectBase._ammunitionToWeaponSystemsDictionary`，protected）。</summary>
        private static readonly System.Reflection.FieldInfo AmmoRefField =
            AccessTools.Field(typeof(ObjectBase), "_ammunitionToWeaponSystemsDictionary");

        /// <summary>
        /// 本次"拆回空机"要**赦免**的弹药名 —— **固有装备**（机炮、箔条这类非挂点系统）用的那些。
        ///
        /// 为什么（用户 2026-10-15："机炮、箔条那些固有的搞没了"；并自己猜到"换挂载的时候就没有加上固有"）：
        /// `PruneAmmoNameTable` 在拆系统时按"**还有没有存活系统在用**"摘弹药名 —— 拆到最后一个系统时，
        /// 连机炮/箔条自己的名字也会被判"没人用"而摘掉。而**换挂载的装载路径不会重建固有装备的弹药实例**
        /// （它们不是挂载），名字就**再也没人注册回来** ⇒ `getAmmunitionByName()` 返回 null ⇒
        /// `PruneStaleAmmunitionGroups` 把它们的组也删了 ⇒ 弹药菜单里"机炮/箔条"整个消失。
        /// ⇒ 拆之前先把这些名字记下来，摘名字时一律跳过。
        /// </summary>
        private static HashSet<string> _keepAmmoNames;

        /// <summary>
        /// 把系统从**原版那几张"只增不减"的反查表**里摘干净。
        ///
        /// 为什么必须做（玩家报告："降落后补充挂载与燃油，重新起飞游戏直接崩溃"）：
        /// 拆旧挂载时 `RemoveFromEverywhere` 只清了 `obp` 上那几张表，
        /// 而原版还有两处**登记过这个系统、却永远不会自动清理**的地方：
        ///   ① `ObjectBase._ammunitionToWeaponSystemsDictionary`（`addAmmunitionToWeaponReference` 写入）
        ///      —— 飞机升空后一开始选武器（`WeaponSelector.GetWeaponSystemsForAmmunition`，`AI.cs` 一大片调用点）
        ///      就会遍历到这些**已经拆掉、弹药模型已销毁**的旧系统 ⇒ 解引用已销毁对象 ⇒ 崩；
        ///   ② `Compartments._systemCompartments[i]._listOfSystems`（`MapColliders` 写入）
        ///      —— 挨打算伤害时会遍历到同样的悬空系统。
        /// 这里把它们一并摘掉。
        /// </summary>
        private static void UnregisterStaleRegistries(ObjectBase obj, WeaponSystem sys)
        {
            if (obj == null || sys == null) return;
            try
            {
                var dict = AmmoRefField != null
                         ? AmmoRefField.GetValue(obj) as Dictionary<string, List<WeaponSystem>> : null;
                if (dict != null)
                    foreach (var kv in dict)
                        if (kv.Value != null) while (kv.Value.Remove(sys)) { }
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 摘弹药反查表异常: " + e.Message); }

            try
            {
                var comp = obj.Compartments;
                var arr = comp != null ? comp._systemCompartments : null;
                if (arr != null)
                    for (int i = 0; i < arr.Length; i++)
                    {
                        var list = arr[i] != null ? arr[i]._listOfSystems : null;
                        if (list != null) while (list.Remove(sys)) { }
                    }
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 摘舱段系统名单异常: " + e.Message); }
        }

        /// <summary>
        /// 把"弹药名 → 弹药实例"表里**这一套挂载带走的**条目摘掉。
        ///
        /// ★ 这是"降落后补挂载+补油、重新起飞就崩"的**真凶**：
        /// 原版 `ObjectBase.addAmmunitionNameToAmmunitionReference` 是
        /// ```csharp
        /// if (!AmmunitionNameToAmmunitionDictionary.ContainsKey(name)) Add(name, ammunition);
        /// ```
        /// —— **键已存在就什么都不做**。拆旧挂载时我们把旧弹药模型 `Destroy` 了，却没人把这张表里的
        /// 旧实例摘掉 ⇒ 重新装挂载时新实例**注册不进去**，表里一直指着**已销毁**的那个 `Ammunition`。
        /// 飞机起飞后一开始选武器（`AI.cs:1599-1651` / `4776`、`AircraftStates/MaritimePatrol.cs:309`
        /// 全是 `AmmunitionNameToAmmunitionDictionary[...]._ap`）就解引用已销毁对象 ⇒ **崩**。
        ///
        /// 只摘**没有任何存活系统还在用**的名字（同名的机炮弹药等要留着）。
        /// </summary>
        private static void PruneAmmoNameTable(ObjectBase obj, WeaponSystem removed, ObjectBaseParameters obp)
        {
            try
            {
                if (obj == null || removed == null) return;
                var names = removed._associatedAmmunitionNames;
                if (names == null || names.Count == 0) return;
                var dict = obj.AmmunitionNameToAmmunitionDictionary;
                if (dict == null) return;

                for (int i = 0; i < names.Count; i++)
                {
                    string n = names[i];
                    if (string.IsNullOrEmpty(n) || !dict.ContainsKey(n)) continue;

                    bool stillUsed = false;
                    var live = obp != null ? obp._weaponSystems : null;
                    if (live != null)
                        for (int k = 0; k < live.Count; k++)
                        {
                            var s2 = live[k];
                            if (s2 == null || ReferenceEquals(s2, removed)) continue;
                            var l2 = s2._associatedAmmunitionNames;
                            if (l2 != null && l2.Contains(n)) { stillUsed = true; break; }
                        }
                    if (stillUsed) continue;
                    // ★ 固有装备（机炮/箔条…）的弹药名一律**不摘** —— 换挂载不会给它们重建弹药实例，
                    //   摘了就再也没人注册回来（用户 2026-10-15："机炮、箔条那些固有的搞没了"）。
                    if (_keepAmmoNames != null && _keepAmmoNames.Contains(n)) continue;

                    try { dict.Remove(n); } catch { /* 忽略 */ }
                    FlightDeckOpsDebug.Diag("FlightDeckOps: 摘掉弹药名表里的 " + n + "（已没有系统再用它）");
                }
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: 摘弹药名表异常: " + e.Message);
            }
        }

        /// <summary>
        /// 清掉 `_obp` 上那几张"弹药组"字典里**已经没有弹药实例背书**的条目。
        ///
        /// 为什么必须有（用户 2026-10-15："飞机整备后，选中整备后的飞机，UI 上无法切换，疑似 null ref"）：
        /// 原版 `Utils.AddAmmunitionGroupToDictionary` 建组是"**只增不减**"——
        /// ```csharp
        /// if (!ammunitionGroups.TryGetValue(key, out value)) { value = new AmmunitionGroup(...); ammunitionGroups.Add(key, value); }
        /// value.addToGroup(ammo);
        /// ```
        /// 而 `PruneAmmoNameTable`（上面那条"补挂载+补油重新起飞就崩"的修复）会在拆挂载时把**弹药名**
        /// 从 `AmmunitionNameToAmmunitionDictionary` 里摘掉 ⇒ 两边**对不上**：名字没了，组还挂着。
        /// 于是 UI 的 `ObjectEffectorsViewModel.CreateWeaponsMenuItems` 照样为这个组建 `WeaponEntry`，
        /// 而 `WeaponEntry..ctor` 里有两处**裸写**（原版没做 null 检查，见 `WeaponEntry.cs:349/494`）：
        /// ```csharp
        /// AmmunitionParameters ap = obj.getAmmunitionByName(_ammo)._ap;   // _ammo = group.Ap._ammunitionFileName
        /// ```
        /// `getAmmunitionByName` 返回 null ⇒ NullReferenceException ⇒ 菜单建不出来 ⇒
        /// `ObjectBaseViewModel` 构造失败 ⇒ 表现成"**这架飞机在 UI 里选不中、切不了**"。
        ///
        /// ⇒ 拆完/换完挂载后统一对一遍：**UI 真会用到的那一个名字**（`group.Ap._ammunitionFileName`）
        ///   在弹药名表里查不到，就把这个组摘掉。（幂等，可重复调用。）
        /// </summary>
        internal static void PruneStaleAmmunitionGroups(ObjectBase obj)
        {
            if (obj == null) return;
            var obp = obj._obp;
            if (obp == null) return;

            int removed = 0;
            removed += PruneGroupDict(obj, obp._launcherAmmunitionGroups);
            removed += PruneGroupDict(obj, obp._gunAmmunitionGroups);
            removed += PruneGroupDict(obj, obp._chaffAmmunitionGroups);
            removed += PruneGroupDict(obj, obp._hardpointAmmunitionGroups);
            removed += PruneGroupDict(obj, obp._fueltankAmmunitionGroups);

            if (removed > 0)
                FlightDeckOpsDebug.Info("FlightDeckOps: " + obj.getUIDAndName()
                    + " 清掉 " + removed + " 个失效弹药组（该弹药名已不在表里，留着会让 UI 建武器菜单时 NRE）");
        }

        /// <summary>单张"弹药组"字典的清理，返回摘掉的条目数。判据＝<see cref="PruneStaleAmmunitionGroups"/> 里说的那个名字。</summary>
        private static int PruneGroupDict(ObjectBase obj, Dictionary<string, AmmunitionGroup> dict)
        {
            if (dict == null || dict.Count == 0) return 0;
            List<string> dead = null;
            try
            {
                foreach (var kv in dict)
                {
                    var g = kv.Value;
                    bool bad = g == null || g.Ap == null;
                    if (!bad)
                    {
                        string name = g.Ap._ammunitionFileName;
                        bad = string.IsNullOrEmpty(name) || obj.getAmmunitionByName(name) == null;
                    }
                    if (bad)
                    {
                        if (dead == null) dead = new List<string>();
                        dead.Add(kv.Key);
                    }
                }
                if (dead != null)
                    for (int i = 0; i < dead.Count; i++)
                    {
                        dict.Remove(dead[i]);
                        FlightDeckOpsDebug.Diag("FlightDeckOps: 摘掉失效弹药组 " + dead[i]);
                    }
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 清弹药组异常: " + e.Message); }
            return dead != null ? dead.Count : 0;
        }

        private static void RemoveFromEverywhere(ObjectBaseParameters obp, WeaponSystem sys)
        {
            try
            {
                // 注意：**不要**在这里清 `sys._containers` 的武器 —— 机炮/箔条这些**固有装备**走容器，
                // 清了就是"整备把机炮/箔条搞没了"（用户 2026-10-15）。挂载实体的清理统一在
                // `ResetToEmpty` 末尾做，用"排除固有系统实体"的方式，见那里的注释。

                // ★ 把这具系统**已经计进机上弹药账**的挂载数**对称退掉**（用户 2026-10-15："UI 显示 2 PL-17 + 10 PL10"）：
                //   `WeaponSystem.increaseLoadedAmmoCount()` 每挂上一枚弹就 `changeAmmunitionAmount(name, +1)`，
                //   而那张账挂在**机体**上、换挂载时不会自己归零（武器系统重建只清各自的 `_loadedAmmunitionCount`）
                //   ⇒ 整备几次就叠几层。原版 `ReseatPreloadedAmmunitionFromMagazine` 就是这么对称退的。
                //   ⚠ 别改用 `ObjectBase.UpdateAmmoCount()` 整体重算 —— 它显式排除 Chaff、又只认弹匣系统，
                //   会把机炮/箔条这类固有装备的账抹成 0（用户 2026-10-15："有固有了，但是数量是 0"）。
                if (sys._loadedAmmunitionCount != null)
                    foreach (var kv in new List<KeyValuePair<string, int>>(sys._loadedAmmunitionCount))
                        if (kv.Value > 0)
                        {
                            // ⚠ **固有装备（机炮/箔条…）的账不退**（用户 2026-10-16："两项在，但数量是 0"）：
                            //   它们的账也是记在各自的 `_loadedAmmunitionCount` 里的，而换挂载的装载路径
                            //   **不会给它们补回来**（不是挂载）⇒ 退一次就永久成 0。
                            if (_keepAmmoNames != null && _keepAmmoNames.Contains(kv.Key)) continue;
                            try { sys.decreaseLoadedAmmoCount(kv.Key, kv.Value); } catch { /* 忽略 */ }
                        }

                if (obp._weaponSystems != null) obp._weaponSystems.Remove(sys);
                if (sys is WeaponSystemGun g && obp._gunWeapons != null) obp._gunWeapons.Remove(g);
                if (sys is WeaponSystemCIWS c && obp._ciwsWeapons != null) obp._ciwsWeapons.Remove(c);
                if (sys is WeaponSystemChaff ch && obp._chaffWeapons != null) obp._chaffWeapons.Remove(ch);
                if (sys is WeaponSystemLauncher l && obp._launcherWeapons != null) obp._launcherWeapons.Remove(l);
                if (sys is WeaponSystemHardpoint h && obp._hardpointWeapons != null) obp._hardpointWeapons.Remove(h);
                if (obp._systems != null) obp._systems.Remove(sys);

                if (obp._systemsDictionary != null)
                {
                    string key = null;
                    foreach (var kv in obp._systemsDictionary)
                    {
                        if (ReferenceEquals(kv.Value, sys)) { key = kv.Key; break; }
                    }
                    if (key != null) obp._systemsDictionary.Remove(key);
                }

                // ★ 再把原版那几张"只增不减"的反查表里的悬空引用摘掉（见 UnregisterStaleRegistries）
                UnregisterStaleRegistries(obp._baseObject, sys);
                // ★★ 还有**最关键的一张**：`AmmunitionNameToAmmunitionDictionary`（弹药名 → 弹药实例）
                PruneAmmoNameTable(obp._baseObject, sys, obp);
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: RemoveFromEverywhere 异常: " + e.Message);
            }
        }

        /// <summary>把"出库时被 Empty 藏起来的模型"重新隐藏（拆回空机时用）。</summary>
        private static void ReapplyEmptyHiddenModels(DeckOpsAircraft entry, ObjectBaseParameters obp)
        {
            try
            {
                if (entry == null || obp == null) return;
                if (obp._subModelsToHide != null) obp._subModelsToHide.Clear();

                for (int i = 0; i < entry.EmptyHiddenModels.Count; i++)
                {
                    var go = entry.EmptyHiddenModels[i];
                    if (go == null) continue;
                    go.SetActive(false);
                    if (obp._subModelsToHide != null && !obp._subModelsToHide.Contains(go))
                        obp._subModelsToHide.Add(go);
                }
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: ReapplyEmptyHiddenModels 异常: " + e.Message);
            }
        }

        private static bool IsEmptyName(string name)
        {
            return !string.IsNullOrEmpty(name) && string.Equals(name, "Empty", StringComparison.OrdinalIgnoreCase);
        }

        // ------------------------------------------------------------------
        //  弹药账目
        // ------------------------------------------------------------------

        /// <summary>
        /// 甲板弹药账目：**退掉账上那套、扣上新装的这套**。口径照原版 `FlightDeck.createLaunchTask`
        /// （`_currentAmmo -= loadout._ammoPoints` + `_accountableAmmunition` 逐项扣），
        /// 扣完由调用方 `UpdateLoadoutsAvailability()` 重算"这套挂载还能装备几架"。
        ///
        /// 用户 2026-10-11："挂载应该和原版一样**从弹药库扣除点数并计算能起多少**"：
        ///   · 起算点＝**下单那一刻**（`PlannedLoadoutIndex`，原版那时就扣了，而实体是按**空机**建的）；
        ///   · 之后**每次换装都调一次** —— 原来是 `AmmoReconciled` 挡着**只调一次**，第二、三次整备白嫖；
        ///   · 换成**空机**也要退 —— 原来那条路直接 `return` 了，没退。
        ///
        /// ⚠️ 已知简化：回收（DeSpawn）时的余弹退还仍按原版口径走（按机上**实物弹药**退），
        ///    所以账目只在"换装"这一侧严格；日志里每次调账都留痕。
        /// </summary>
        private static void ReconcileAmmo(DeckOpsAircraft entry, FlightDeck deck, Loadout chosen)
        {
            try
            {
                // "账上那套"：**第一次**是下单时原版扣过的那套（`PlannedLoadoutIndex`，那会儿实体是按
                // 空机建的）；之后由本函数自己维护（`AmmoPaidLoadout`）。
                Loadout paid = entry.AmmoPaidLoadout;
                if (paid == null && !entry.AmmoReconciled) paid = PlannedLoadoutOf(entry);
                entry.AmmoReconciled = true;

                bool same = (paid == null && chosen == null)
                            || (paid != null && chosen != null
                                && string.Equals(paid.Name, chosen.Name, StringComparison.OrdinalIgnoreCase));
                if (!same)
                {
                    if (paid != null) ApplyLoadoutCost(deck, paid, +1);      // 退上一套
                    if (chosen != null) ApplyLoadoutCost(deck, chosen, -1);  // 扣这一套
                    FlightDeckOpsDebug.Info("FlightDeckOps: " + entry.DisplayName + " 弹药调账 退还="
                        + (paid != null ? paid.Name : "无") + " 扣减="
                        + (chosen != null ? chosen.Name : "（空机）") + "，甲板余量="
                        + (deck != null ? deck._currentAmmo.ToString("0.#") : "?"));
                }
                else if (chosen != null && entry.TopUpPoints > 0.01f)
                {
                    // ★ **同挂载补弹**：整套不用退/扣，只扣"打掉的那部分"——
                    //   点数与专项弹药都在 `PrepareTopUp` 里按满挂载减机上剩余算好了。
                    if (deck != null)
                    {
                        deck._currentAmmo -= entry.TopUpPoints;
                        if (entry.TopUpAccountable != null && deck._accountableAmmunition != null)
                        {
                            foreach (var kv in entry.TopUpAccountable)
                            {
                                int cur;
                                if (!deck._accountableAmmunition.TryGetValue(kv.Key, out cur)) cur = 0;
                                deck._accountableAmmunition[kv.Key] = cur - kv.Value;
                            }
                        }
                        FlightDeckOpsDebug.Info("FlightDeckOps: " + entry.DisplayName + " 同挂载补弹扣账 "
                            + entry.TopUpPoints.ToString("0.#") + " 点（"
                            + (entry.TopUpFraction * 100f).ToString("0") + "%），甲板余量="
                            + deck._currentAmmo.ToString("0.#"));
                    }
                    // 只扣一次（重试时不再重复扣）
                    entry.TopUpPoints = 0f;
                    entry.TopUpAccountable = null;
                }
                entry.AmmoPaidLoadout = chosen;      // 账上那套＝刚装上的这套（空机＝null）
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: ReconcileAmmo 异常: " + e);
            }
        }

        /// <summary>下单时原版扣点数用的那套挂载（拿不到返回 null）。</summary>
        private static Loadout PlannedLoadoutOf(DeckOpsAircraft entry)
        {
            try
            {
                var vt = entry != null ? entry.VehicleType : null;
                if (vt == null || vt._loadouts == null) return null;
                if (entry.PlannedLoadoutIndex < 0 || entry.PlannedLoadoutIndex >= vt._loadouts.Count) return null;
                return vt._loadouts[entry.PlannedLoadoutIndex];
            }
            catch { return null; }
        }

        /// <summary>这架**账上当前记着**的那套挂载（`ReconcileAmmo` 的口径）。</summary>
        internal static Loadout PaidLoadoutOf(DeckOpsAircraft entry)
        {
            if (entry == null) return null;
            if (entry.AmmoPaidLoadout != null) return entry.AmmoPaidLoadout;
            return entry.AmmoReconciled ? null : PlannedLoadoutOf(entry);
        }

        // ------------------------------------------------------------------
        //  同挂载补弹（用户 2026-10-18）
        // ------------------------------------------------------------------

        private static readonly Dictionary<string, float> AmmoPointsCache =
            new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, string> SupplyCategoryCache =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>单个弹种的**弹药点数**（ammunition ini 的 `General/AmmoPoints`；查不到按 0）。</summary>
        private static float AmmoPointsOf(string ammoName)
        {
            if (string.IsNullOrEmpty(ammoName)) return 0f;
            float v;
            if (AmmoPointsCache.TryGetValue(ammoName, out v)) return v;
            try
            {
                var ini = Utils.openIniFile("/ammunition", "/" + ammoName + ".ini", false, true);
                v = ini != null ? ini.readValue("General", "AmmoPoints", 0f) : 0f;
            }
            catch { v = 0f; }
            AmmoPointsCache[ammoName] = v;
            return v;
        }

        /// <summary>单个弹种的**专项弹药类别**（`General/SupplyCategory`；没有按空）。</summary>
        private static string SupplyCategoryOf(string ammoName)
        {
            if (string.IsNullOrEmpty(ammoName)) return "";
            string v;
            if (SupplyCategoryCache.TryGetValue(ammoName, out v)) return v;
            try
            {
                var ini = Utils.openIniFile("/ammunition", "/" + ammoName + ".ini", false, true);
                v = ini != null ? ini.readValue("General", "SupplyCategory", "") : "";
            }
            catch { v = ""; }
            SupplyCategoryCache[ammoName] = v ?? "";
            return v ?? "";
        }

        /// <summary>
        /// **同挂载补弹**：目标挂载 == 当前装配时，算出"缺多少弹"（按**弹药点数**之比）。
        ///
        /// 用户 2026-10-18："需要能够整备与当前相同的挂载，能否按回收的弹药点数之比折算需要的整备时间？"
        ///   · `TopUpPoints` ＝ 满挂载点数 − 机上剩余点数（逐弹种算）。
        ///   · `TopUpFraction` ＝ 缺额 / 满挂载点数 —— 整备时间按它缩放。
        ///   · `TopUpAccountable` ＝ 缺的专项弹药（类别 → 件数），扣账/够不够都用它。
        /// 换挂载时三个字段清零（**整套重来**，时间不折）。
        /// </summary>
        internal static void PrepareTopUp(DeckOpsAircraft entry, Loadout target)
        {
            if (entry == null) return;
            entry.TopUpPoints = 0f;
            entry.TopUpFraction = 0f;
            entry.TopUpAccountable = null;
            try
            {
                var obj = entry.Vehicle;
                if (obj == null || target == null) return;
                // 只有"目标 == 当前装配"才按缺额补；换挂载一律整套重来
                if (!string.Equals(entry.InstalledLoadoutName ?? "", target.Name ?? "", StringComparison.OrdinalIgnoreCase))
                    return;

                var full = target.AmmunitionAmounts;
                var have = obj.AmmunitionAmountDictionary;
                float fullPts = 0f, missPts = 0f;
                int fullCnt = 0, missCnt = 0;
                Dictionary<string, int> missCat = null;

                if (full != null && full.Count > 0)
                {
                    foreach (var kv in full)
                    {
                        int fullN = kv.Value;
                        if (fullN <= 0) continue;
                        float p = AmmoPointsOf(kv.Key);
                        fullPts += p * fullN;
                        fullCnt += fullN;

                        int haveN = 0;
                        if (have != null) have.TryGetValue(kv.Key, out haveN);
                        int miss = fullN - Mathf.Clamp(haveN, 0, fullN);
                        if (miss <= 0) continue;

                        missPts += p * miss;
                        missCnt += miss;
                        string cat = SupplyCategoryOf(kv.Key);
                        if (!string.IsNullOrEmpty(cat))
                        {
                            if (missCat == null)
                                missCat = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                            int c;
                            missCat.TryGetValue(cat, out c);
                            missCat[cat] = c + miss;
                        }
                    }

                    if (fullPts <= 0.01f)
                    {
                        // 点数表读不到（弹药 ini 缺失）→ 退化成"件数之比"
                        entry.TopUpFraction = fullCnt > 0
                            ? Mathf.Clamp01((float)missCnt / fullCnt) : 0f;
                        entry.TopUpPoints = Mathf.Max(0f, target._ammoPoints) * entry.TopUpFraction;
                        entry.TopUpAccountable = missCat;
                        return;
                    }
                }
                else
                {
                    // 没有逐项清单 → 用"机上剩余点数 / 满套点数"估
                    float remain = 0f;
                    if (have != null)
                        foreach (var kv in have) remain += AmmoPointsOf(kv.Key) * kv.Value;
                    try
                    {
                        var sups = obj._obp != null ? obj._obp._supplySystems : null;
                        if (sups != null)
                            for (int i = 0; i < sups.Count; i++)
                                if (sups[i] != null) remain += sups[i]._currentAmmo;
                    }
                    catch { /* 忽略 */ }

                    fullPts = Mathf.Max(0f, target._ammoPoints);
                    missPts = Mathf.Max(0f, fullPts - remain);
                    if (fullPts > 0.01f && missPts > 0.01f && target._accountableAmmunition != null)
                    {
                        float f = Mathf.Clamp01(missPts / fullPts);
                        missCat = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                        foreach (var kv in target._accountableAmmunition)
                        {
                            int c = Mathf.CeilToInt(kv.Value * f);
                            if (c > 0) missCat[kv.Key] = c;
                        }
                    }
                }

                entry.TopUpPoints = Mathf.Max(0f, missPts);
                entry.TopUpFraction = fullPts > 0.01f ? Mathf.Clamp01(missPts / fullPts) : 0f;
                entry.TopUpAccountable = missCat;
                if (entry.TopUpPoints > 0.01f)
                    FlightDeckOpsDebug.Diag("FlightDeckOps: " + entry.DisplayName + " 同挂载补弹：缺 "
                        + entry.TopUpPoints.ToString("0.#") + " 点 / 满 " + fullPts.ToString("0.#")
                        + " 点 = " + (entry.TopUpFraction * 100f).ToString("0") + "%"
                        + (missCat != null ? "，专项 " + missCat.Count + " 类" : ""));
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: PrepareTopUp 异常（当作不补弹）: " + e.Message);
            }
        }

        /// <summary>
        /// 换这套挂载**现在扣得起吗**（用户 2026-10-11："挂载应该和原版一样从弹药库扣除点数
        /// **并计算能起多少**"）。口径照原版 `FlightDeck.CanLaunchVehicle`：**弹药点数**够，
        /// 而且**专项弹药**（`_accountableAmmunition`）逐项够。
        ///
        /// 但按**净变化**算：这次换装会先把账上那套退回来（见 `ReconcileAmmo`），
        /// 所以只需要付得起"新的 − 旧的"这点差额。
        /// </summary>
        internal static bool CanAfford(DeckOpsAircraft entry, FlightDeck deck, Loadout chosen, out string lack)
        {
            lack = "";
            try
            {
                if (deck == null || chosen == null) return true;
                Loadout paid = PaidLoadoutOf(entry);

                // ★ **同挂载补弹**：只付"打掉的那部分"（`PrepareTopUp` 已算好点数/专项）
                if (paid != null && string.Equals(paid.Name, chosen.Name, StringComparison.OrdinalIgnoreCase))
                {
                    if (entry.TopUpPoints > 0.01f && deck._currentAmmo < entry.TopUpPoints - 1e-3f)
                    {
                        lack = DeckOpsUiText.Fill("LackAmmoPoints", "弹药点数不足，需 ${Need}，余 ${Have}",
                                                  "not enough ammo points (need ${Need}, have ${Have})",
                                                  "Need", entry.TopUpPoints.ToString("0.#"),
                                                  "Have", deck._currentAmmo.ToString("0.#"));
                        return false;
                    }
                    if (entry.TopUpAccountable != null && deck._accountableAmmunition != null)
                    {
                        foreach (var kv in entry.TopUpAccountable)
                        {
                            int have;
                            if (!deck._accountableAmmunition.TryGetValue(kv.Key, out have)) have = 0;
                            if (have < kv.Value)
                            {
                                lack = DeckOpsUiText.Fill("LackAmmoItem", "${Name} 数量不足，需 ${Need}，余 ${Have}",
                                                          "not enough ${Name} (need ${Need}, have ${Have})",
                                                          "Name", kv.Key, "Need", kv.Value.ToString(), "Have", have.ToString());
                                return false;
                            }
                        }
                    }
                    return true;
                }

                float need = chosen._ammoPoints - (paid != null ? paid._ammoPoints : 0f);
                if (need > 0f && deck._currentAmmo < need - 1e-3f)
                {
                    lack = DeckOpsUiText.Fill("LackAmmoPoints", "弹药点数不足，需 ${Need}，余 ${Have}",
                                              "not enough ammo points (need ${Need}, have ${Have})",
                                              "Need", need.ToString("0.#"), "Have", deck._currentAmmo.ToString("0.#"));
                    return false;
                }
                if (chosen._accountableAmmunition != null && deck._accountableAmmunition != null)
                {
                    foreach (var kv in chosen._accountableAmmunition)
                    {
                        int refund = 0;                          // 退回来多少（上一套也用这个专项弹药）
                        if (paid != null && paid._accountableAmmunition != null)
                            paid._accountableAmmunition.TryGetValue(kv.Key, out refund);
                        int want = kv.Value - refund;
                        if (want <= 0) continue;
                        int have;
                        if (!deck._accountableAmmunition.TryGetValue(kv.Key, out have)) have = 0;
                        if (have < want)
                        {
                            lack = DeckOpsUiText.Fill("LackAmmoItem", "${Name} 数量不足，需 ${Need}，余 ${Have}",
                                                      "not enough ${Name} (need ${Need}, have ${Have})",
                                                      "Name", kv.Key, "Need", want.ToString(), "Have", have.ToString());
                            return false;
                        }
                    }
                }
                return true;
            }
            catch { lack = ""; return true; }
        }

        /// <summary>sign=+1 退还、sign=-1 扣减。</summary>
        private static void ApplyLoadoutCost(FlightDeck deck, Loadout loadout, int sign)
        {
            if (deck == null || loadout == null) return;

            deck._currentAmmo += sign * loadout._ammoPoints;

            if (loadout._accountableAmmunition != null && deck._accountableAmmunition != null)
            {
                foreach (var kv in loadout._accountableAmmunition)
                {
                    if (!deck._accountableAmmunition.ContainsKey(kv.Key))
                    {
                        if (sign > 0) deck._accountableAmmunition[kv.Key] = 0;
                        else continue;
                    }
                    int v = deck._accountableAmmunition[kv.Key] + sign * kv.Value;
                    deck._accountableAmmunition[kv.Key] = v < 0 ? 0 : v;
                }
            }
        }

        /// <summary>
        /// **退还机上"没打出去"的弹药**（用户 2026-10-11 问："原版会回收没有打出的弹药吗"——**会**）。
        ///
        /// 原版是在飞行甲板任务链走到 `DeSpawn` 那一刻做的（`DeSpawn.onEnter`）：按机上
        /// `AmmunitionAmountDictionary`（**此刻还剩的**按弹种计件数 —— 打出去的已经不在里面了）
        /// 逐弹种查 `ammunition/&lt;弹种&gt;.ini`：
        ///   · `[General] SupplyCategory` 非空 → 还进**专项弹药库** `_accountableAmmunition[类别] += 件数`；
        ///   · 否则 → `_currentAmmo += [General] AmmoPoints × 件数`（按**每件**弹药的点数退，不是按挂载原价）。
        /// 机上 `_supplySystems` 的余量（点数 + 专项弹药）也一并还，最后 `UpdateLoadoutsAvailability()`。
        ///
        /// **mod 必须自己补这一步**：mod 的回收是 `DeckOpsLanding.TickRecall` **自己**
        /// `destroyObject` 收尾的，没走原版那条状态链，而 `destroyObject` 里**没有任何退弹药代码**
        /// —— 不补的话，整备扣掉的点数永远回不来。
        ///
        /// ⚠ 原版的脾气照抄：**某个弹种 ini 打不开就直接 `return`**，整段退还中断（可能一点都不退）。
        /// </summary>
        internal static void RefundUnfiredAmmo(ObjectBase veh, FlightDeck deck)
        {
            if (veh == null || deck == null) return;
            try
            {
                var dict = veh.AmmunitionAmountDictionary;
                if (dict != null)
                {
                    foreach (var kv in dict)
                    {
                        var ini = Utils.openIniFile("/ammunition", "/" + kv.Key + ".ini", false, true);
                        if (ini == null) return;                 // 原版就是这么直接 return 的
                        string cat = ini.readValue("General", "SupplyCategory", "");
                        if (!string.IsNullOrEmpty(cat))
                        {
                            int cur;
                            if (deck._accountableAmmunition.TryGetValue(cat, out cur))
                                deck._accountableAmmunition[cat] = cur + kv.Value;
                            else
                                deck._accountableAmmunition.Add(cat, kv.Value);
                        }
                        else
                        {
                            deck._currentAmmo += ini.readValue("General", "AmmoPoints", 0f) * (float)kv.Value;
                        }
                    }
                }

                var obp = veh._obp;
                var sups = obp != null ? obp._supplySystems : null;
                if (sups != null)
                {
                    for (int i = 0; i < sups.Count; i++)
                    {
                        var sys = sups[i];
                        if (sys == null) continue;
                        deck._currentAmmo += sys._currentAmmo;
                        if (sys._accountableAmmunition == null) continue;
                        foreach (var kv in sys._accountableAmmunition)
                        {
                            int cur;
                            if (deck._accountableAmmunition.TryGetValue(kv.Key, out cur))
                                deck._accountableAmmunition[kv.Key] = cur + kv.Value;
                            else
                                deck._accountableAmmunition.Add(kv.Key, kv.Value);
                        }
                    }
                }

                deck.UpdateLoadoutsAvailability(obp != null ? obp._objectIniName : "");
                FlightDeckOpsDebug.Info("FlightDeckOps: " + SafeName(veh)
                    + " 退回机上未打出的弹药，甲板余量=" + deck._currentAmmo.ToString("0.#"));
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: RefundUnfiredAmmo 异常: " + e.Message);
            }
        }

        private static string SafeName(ObjectBase ob)
        {
            try { return ob == null ? "?" : ob.getUIDAndName(); } catch { return "?"; }
        }

        // ------------------------------------------------------------------
        //  装配工具
        // ------------------------------------------------------------------

        /// <summary>机型 ini：统一走 DeckOpsIni（保证 #!extend / #!prepend / copy 链都生效）。</summary>
        private static IniHandler ResolveIni(ObjectBaseParameters obp)
        {
            return DeckOpsIni.Resolve(obp);
        }

        /// <summary>
        /// 把出库时被 Empty 藏掉的模型放出来（**不清空快照**，拆回空机时还要用）。
        /// </summary>
        private static void RestoreHiddenModels(DeckOpsAircraft entry, ObjectBaseParameters obp)
        {
            int n = 0;
            for (int i = 0; i < entry.EmptyHiddenModels.Count; i++)
            {
                var go = entry.EmptyHiddenModels[i];
                if (go == null) continue;
                try
                {
                    go.SetActive(true);
                    if (obp._subModelsToHide != null) obp._subModelsToHide.Remove(go);
                    n++;
                }
                catch (Exception e)
                {
                    FlightDeckOpsDebug.Diag("FlightDeckOps: 恢复模型失败 " + go.name + ": " + e.Message);
                }
            }
            if (n > 0) FlightDeckOpsDebug.Diag("FlightDeckOps: 恢复被 Empty 隐藏的模型 " + n + " 个");
        }

        /// <summary>藏一个子模型对象（连同 `_subModelsToHide` 记账一起）。</summary>
        private static void HideOne(ObjectBaseParameters obp, string name)
        {
            try
            {
                if (obp == null || obp._objectsDictionary == null || name == null) return;
                GameObject go;
                if (!obp._objectsDictionary.TryGetValue(name, out go) || go == null) return;
                go.SetActive(false);
                if (obp._subModelsToHide != null && !obp._subModelsToHide.Contains(go)) obp._subModelsToHide.Add(go);
            }
            catch { /* 忽略 */ }
        }

        /// <summary>
        /// 复刻原版给某个挂载变体藏子模型的两条路径（**两条都要走**）：
        ///   ① 外层：`[WeaponSystems] &lt;变体&gt;_SubModelsToHide=`（`ObjectBaseLoader.cs:2133`）
        ///   ② 内层：`[WeaponSystemN&lt;变体&gt;] SubModelsToHide=`（原版只在 `Empty` 分支走它，
        ///      见 `ObjectBaseLoader.cs:2157`）
        /// </summary>
        internal static void HideSubModelsFromIni(IniHandler ini, ObjectBaseParameters obp)
        {
            try
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                CollectHidableNames(ini, obp._loadoutVariant, names);
                if (names.Count == 0) return;

                foreach (string k in names)
                {
                    // 原版那两行**连变体一起藏**：本体 + `<名>d`（损伤模型）+ `_lod1` / `_lod2`
                    //（见 `ObjectBaseLoader.cs:1669-1684`）
                    HideOne(obp, k);
                    HideOne(obp, k + "d");
                    HideOne(obp, k + "_lod1");
                    HideOne(obp, k + "_lod2");
                }
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: HideSubModelsFromIni 异常: " + e.Message);
            }
        }

        /// <summary>
        /// 把**任何一个挂载变体声明过要藏**的子模型全部重新显示出来（换挂载前的"归零"）。
        ///
        /// 为什么必须这么做（用户 2026-10-13："EA-6B 在甲板上整备后，没有应该有的干扰吊舱"）：
        /// 原版**没有**"恢复显示"的路径（只 `SetActive(false)`，从不 SetActive(true)），
        /// 而飞机是以 `Empty` 挂载建出来的 —— EA-6B 的 `Empty_SubModelsToHide=ALQ-99_Pod_L,
        /// ALQ-99_Pod_R,ALQ-99_Pod_C` 把三具干扰吊舱藏了。整备换回 EW 时没人把它们放出来，
        /// 于是"整备完反而没有吊舱"。这里先全放出来，再由 `HideSubModelsFromIni` 按新变体藏回去。
        /// </summary>
        internal static void RestoreAllHidableModels(IniHandler ini, ObjectBaseParameters obp)
        {
            try
            {
                if (ini == null || obp == null || obp._objectsDictionary == null) return;
                var names = new HashSet<string>(StringComparer.Ordinal);
                CollectHidableNames(ini, null, names);          // null = 所有变体
                if (names.Count == 0) return;

                int n = 0;
                foreach (string k in names)
                {
                    GameObject go;
                    if (!obp._objectsDictionary.TryGetValue(k, out go) || go == null) continue;
                    if (go.activeSelf) continue;
                    go.SetActive(true);
                    if (obp._subModelsToHide != null) obp._subModelsToHide.Remove(go);
                    n++;
                }
                if (n > 0) FlightDeckOpsDebug.Diag("FlightDeckOps: 恢复可藏子模型 " + n + " 个（换挂载前归零）");
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: RestoreAllHidableModels 异常: " + e.Message);
            }
        }

        /// <summary>
        /// 收集"这个机型会藏哪些子模型"：`variant == null` 收**所有变体**的，否则只收那一个变体。
        /// 两个来源：`[WeaponSystems]` 里所有 `&lt;变体&gt;_SubModelsToHide=` 键 +
        /// 所有 `[WeaponSystemN&lt;变体&gt;]` 段里的 `SubModelsToHide=` 键。
        /// </summary>
        private static void CollectHidableNames(IniHandler ini, string variant, HashSet<string> into)
        {
            if (ini == null || into == null) return;
            string suffix = variant == null ? null : variant + "_SubModelsToHide";

            // ① 外层：`[WeaponSystems] <变体>_SubModelsToHide=x,y`
            try
            {
                foreach (string key in ini.GetAllKeysOfSection("WeaponSystems"))
                {
                    if (string.IsNullOrEmpty(key)) continue;
                    if (suffix != null)
                    {
                        if (!string.Equals(key, suffix, StringComparison.OrdinalIgnoreCase)) continue;
                    }
                    else if (!key.EndsWith("_SubModelsToHide", StringComparison.OrdinalIgnoreCase)) continue;
                    AddCsv(into, ini.readValue("WeaponSystems", key, ""));
                }
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 扫 WeaponSystems 键异常: " + e.Message); }

            // ② 内层：`[WeaponSystemN<变体>] SubModelsToHide=x,y`
            try
            {
                foreach (string sec in ini.getNamesOfAllSections())
                {
                    if (string.IsNullOrEmpty(sec)) continue;
                    if (!sec.StartsWith("WeaponSystem", StringComparison.OrdinalIgnoreCase)) continue;
                    if (variant != null && !sec.EndsWith(variant, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!ini.doesKeyExist(sec, "SubModelsToHide")) continue;
                    AddCsv(into, ini.readValue(sec, "SubModelsToHide", ""));
                }
            }
            catch (Exception e) { FlightDeckOpsDebug.Diag("FlightDeckOps: 扫挂载段异常: " + e.Message); }
        }

        private static void AddCsv(HashSet<string> into, string csv)
        {
            if (into == null || string.IsNullOrEmpty(csv)) return;
            foreach (string part in csv.Split(','))
            {
                string k = part.Trim();
                if (k.Length > 0) into.Add(k);
            }
        }

        // ------------------------------------------------------------------
        //  传感器：按挂载变体同步
        // ------------------------------------------------------------------

        /// <summary>
        /// 让 `obp._sensorSystems` 与当前 `_loadoutVariant` 声明的一致。
        ///
        /// 原版只在**建飞机的那一刻**按 `WeaponSystems/&lt;变体&gt;_SensorsToRemove=5,6,7`
        /// 决定建哪些传感器（`ObjectBaseLoader.loadSensorSystems`，`ObjectBaseLoader.cs:1948-1954`），
        /// 之后**没有任何"换变体就换传感器"的路径** —— 而 mod 是在甲板上就地换挂载，
        /// 所以必须自己对齐。EA-6B 就是典型：以 `Empty` 建出来时 5/6/7 号（三具 ALQ-99 ECM）被摘掉，
        /// 整备换 EW 后必须补回来，否则"看得见吊舱、却没有干扰能力"。
        ///
        /// 做法＝集合差：目标集合 T（本变体不摘的传感器段）与现有集合 P 求差，多的摘、缺的补。
        /// 两边相同（绝大多数机型）⇒ 一步不动。
        /// </summary>
        internal static void SyncSensors(IniHandler ini, ObjectBaseParameters obp, ObjectBase obj)
        {
            try
            {
                if (ini == null || obp == null || obj == null) return;
                if (!ini.doesSectionExist("SensorSystems")) return;
                if (obp._sensorSystems == null) return;

                int num = 1;
                try { num = ini.readValue("SensorSystems", "NumberOfSensorSystems", 1); }
                catch { num = 1; }
                if (num <= 0) return;

                // 目标：本变体要摘的那几个序号
                var remove = new HashSet<int>();
                try
                {
                    var csv = ini.readValue("WeaponSystems", obp._loadoutVariant + "_SensorsToRemove", new List<int>());
                    if (csv != null) foreach (int i in csv) remove.Add(i);
                }
                catch { /* 没写这个键 = 一个都不摘 */ }

                // 段名解析同原版：有 `SensorSystemN_<nation>` 就用它
                Func<int, string> sectionOf = i =>
                    ini.doesSectionExist("SensorSystem" + i + "_" + obp._nation)
                        ? "SensorSystem" + i + "_" + obp._nation
                        : "SensorSystem" + i;

                // 现有集合（按段名）
                var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var s in obp._sensorSystems)
                    if (s != null && !string.IsNullOrEmpty(s._sectionName)) present.Add(s._sectionName);

                int added = 0, removed = 0, suspended = 0;
                for (int i = 1; i <= num; i++)
                {
                    string sec = sectionOf(i);
                    bool want = !remove.Contains(i);
                    bool have = present.Contains(sec);
                    if (want && !have) { if (AddSensor(ini, obp, obj, sec)) added++; }
                    else if (want && have)
                    {
                        // ★ 整备后重新上电：空机出库时 OECM 传感器是"建好但停机"的（见 EnsureEcmStubs），
                        //   换到带电子战的挂载就把它开回来。**实例必须保持不变** ——
                        //   地图上的干扰锥（`JamConeViewModel`）是绑在某个 `SensorSystemECM` 实例上的，
                        //   销毁重建会让地图永远看不到这架飞机的 OECM 范围。
                        var s = FindSensor(obp, sec);
                        if (IsOffensiveEcm(s))
                        {
                            try { s.IsOn.Value = true; } catch { /* 忽略 */ }
                        }
                    }
                    else if (!want && have)
                    {
                        // ★ 进攻型 ECM **只停用、不销毁**（同上：保住地图干扰锥的实例绑定）。
                        //   其它类型的传感器（雷达/ESM 等）照旧摘掉。
                        if (TrySuspendSensor(obp, sec)) suspended++;
                        else if (RemoveSensor(obp, sec, i)) removed++;
                    }
                }

                if (added > 0 || removed > 0 || suspended > 0)
                    FlightDeckOpsDebug.Info("FlightDeckOps: 传感器随挂载同步（" + obp._loadoutVariant
                        + "）新增 " + added + " 个 / 摘除 " + removed + " 个 / 停用 OECM " + suspended + " 个");
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: SyncSensors 异常: " + e.Message);
            }
        }

        /// <summary>按段名找 `_sensorSystems` 里的传感器（找不到 null）。</summary>
        private static SensorSystem FindSensor(ObjectBaseParameters obp, string section)
        {
            try
            {
                if (obp == null || obp._sensorSystems == null || string.IsNullOrEmpty(section)) return null;
                for (int i = 0; i < obp._sensorSystems.Count; i++)
                {
                    var s = obp._sensorSystems[i];
                    if (s != null && string.Equals(s._sectionName, section, StringComparison.OrdinalIgnoreCase)) return s;
                }
            }
            catch { /* 忽略 */ }
            return null;
        }

        /// <summary>是不是**进攻型 / 通用** ECM（只有这两种会在原版地图上画干扰锥）。</summary>
        internal static bool IsOffensiveEcm(SensorSystem s)
        {
            try
            {
                var ecm = s as SensorSystemECM;
                if (ecm == null || ecm._ecm == null || ecm._ecm._ep == null) return false;
                var t = ecm._ecm._ep._type;
                return t == ECMParameters.ECMType.Offensive || t == ECMParameters.ECMType.Universal;
            }
            catch { return false; }
        }

        /// <summary>
        /// **停用**一段进攻型 ECM（保留实例与所有登记），返回 false = 不是进攻型 ECM（调用方照旧摘除）。
        ///
        /// 为什么不摘：原版地图的干扰锥是 `MapUnitViewModel` 在**这架飞机第一次进绘图板时**
        /// 从 `_obp._ecmSystems` 里挑一具 Offensive/Universal 的实例、把 `JamConeViewModel`
        /// **绑死在这个实例上**（`JamConeViewModel` 构造只收 `SensorSystemECM`）。
        /// 我们整备时如果把它 `RemoveSensor` 掉，之后再 `AddSensor` 出来的是**新实例** ——
        /// 地图绑的还是旧实例，于是"这架电子战飞机地图上没有 OECM 范围"（用户 2026-10-17）。
        /// 停用（`IsOn=false` + 清掉干扰目标）就够：`JamTask`/自动干扰都按 `IsOn` 过滤，
        /// 吊舱也被挂载变体藏起来了，空机上不会真的干扰。
        /// </summary>
        private static bool TrySuspendSensor(ObjectBaseParameters obp, string section)
        {
            try
            {
                var s = FindSensor(obp, section);
                if (!IsOffensiveEcm(s)) return false;
                var ecm = (SensorSystemECM)s;
                try { ecm.IsOn.Value = false; } catch { }
                try
                {
                    ecm._associatedTarget = null;
                    ecm._geoPositionTargeted = false;
                    if (ecm._ecm != null) ecm._ecm.ceaseOffensiveJam();
                }
                catch { /* 忽略 */ }
                FlightDeckOpsDebug.Diag("FlightDeckOps: 停用 OECM 传感器 " + section + "（保留实例，地图干扰锥绑定不断）");
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// **空机出库时先把 OECM 传感器建出来（不 init、不启用）** —— 供 `DeckOpsOecmSensorStubPatch`
        /// 在 `ObjectBaseLoader.loadSensorSystems` 之后调用。
        ///
        /// 时间线（这是关键）：
        ///   ① 原版建模：`loadSensorSystems` 按 `Empty_SensorsToRemove` 把 5/6/7 号 ALQ-99 摘掉；
        ///   ② `createAircraft` 里对 `_systems` 逐个 `init()`（ECM 在这一步登记进 `_ecmSystems`）；
        ///   ③ `SetFinalSettings` → `AddObjectToItsTaskforce` → `UpdateOwnPlottingState` →
        ///      地图的 `MapUnitViewModel` 在这里**一次性**挑 ECM 实例建干扰锥。
        /// ⇒ 必须在 ② 之前把实例放进 `_systems`（让 ② 只 init 一次），否则 ③ 时挑不到任何
        ///   Offensive/Universal ECM，这架飞机**整局都不会有干扰锥**。
        /// </summary>
        internal static void EnsureEcmStubs(ObjectBaseParameters obp, IniHandler ini)
        {
            try
            {
                // 只对**本 mod 自己发起的出库**补：原版/别的舰的 Empty 出库不要动（否则等于白送干扰能力）
                if (!EcmStubSpawn) return;
                if (obp == null || ini == null || obp._sensorSystems == null) return;
                if (!string.Equals(obp._loadoutVariant, "Empty", StringComparison.OrdinalIgnoreCase)) return;
                if (!ini.doesSectionExist("SensorSystems")) return;
                int num = 1;
                try { num = ini.readValue("SensorSystems", "NumberOfSensorSystems", 0); } catch { /* 忽略 */ }
                if (num <= 0) return;

                var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < obp._sensorSystems.Count; i++)
                {
                    var s = obp._sensorSystems[i];
                    if (s != null && !string.IsNullOrEmpty(s._sectionName)) present.Add(s._sectionName);
                }

                int added = 0;
                for (int i = 1; i <= num; i++)
                {
                    string sec = ini.doesSectionExist("SensorSystem" + i + "_" + obp._nation)
                        ? "SensorSystem" + i + "_" + obp._nation
                        : "SensorSystem" + i;
                    if (present.Contains(sec) || !ini.doesSectionExist(sec)) continue;
                    if (!string.Equals(ini.readValue(sec, "Type", ""), "ECM", StringComparison.OrdinalIgnoreCase)) continue;

                    string sysName = ini.readValue(sec, "SystemName", sec);
                    ECMParameters.ECMType type;
                    try { type = new ECMParameters(sysName)._type; } catch { continue; }
                    if (type != ECMParameters.ECMType.Offensive && type != ECMParameters.ECMType.Universal) continue;

                    // ⚠ **不要在这里 init()**：`createAircraft` 稍后会统一对 `_systems` 调 init，
                    //   这里再 init 一次会往 `_ecmSystems` 里重复登记同一具 ECM。
                    var ecmSensor = new SensorSystemECM();
                    ecmSensor.LoadFromInI(ini, sec, obp);
                    if (obp._systems != null) obp._systems.Add(ecmSensor);
                    obp._sensorSystems.Add(ecmSensor);
                    if (obp._systemsDictionary != null && !obp._systemsDictionary.ContainsKey(sec))
                        obp._systemsDictionary.Add(sec, ecmSensor);
                    present.Add(sec);
                    added++;
                }

                if (added > 0)
                    FlightDeckOpsDebug.Diag("FlightDeckOps: 空机出库：预建 OECM 传感器 " + added
                        + " 个（空机状态停机；只为了让地图能绑定干扰锥）");
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: EnsureEcmStubs 异常: " + e.Message);
            }
        }

        /// <summary>
        /// **正在由 mod 发起一次出库**（`launchVehicle` 同步路径内）—— 只有这时候才允许
        /// `EnsureEcmStubs` 给 Empty 变体补 OECM 实例，别影响原版/别的舰。
        /// </summary>
        internal static bool EcmStubSpawn;

        /// <summary>空机状态下把机上所有进攻型 ECM 停机（建过实例但不要真的干扰）。</summary>
        internal static void SuspendOffensiveEcm(ObjectBase obj)
        {
            try
            {
                var obp = obj != null ? obj._obp : null;
                if (obp == null || obp._ecmSystems == null) return;
                for (int i = 0; i < obp._ecmSystems.Count; i++)
                {
                    var s = obp._ecmSystems[i];
                    if (s == null || !IsOffensiveEcm(s)) continue;
                    try { s.IsOn.Value = false; } catch { }
                    try
                    {
                        s._associatedTarget = null;
                        s._geoPositionTargeted = false;
                        if (s._ecm != null) s._ecm.ceaseOffensiveJam();
                    }
                    catch { /* 忽略 */ }
                }
            }
            catch { /* 忽略 */ }
        }

        /// <summary>照原版 `loadSensorSystems` 的 `Type=` 分派建一个传感器并登记。</summary>
        private static bool AddSensor(IniHandler ini, ObjectBaseParameters obp, ObjectBase obj, string section)
        {
            try
            {
                if (!ini.doesSectionExist(section)) return false;
                string type = ini.readValue(section, "Type", "");
                SensorSystem s;
                switch (type)
                {
                    case "Visual":          s = new SensorSystemVisual(); s._systemType = BaseSystem.SystemType.SensorVisual; break;
                    case "Infrared":        s = new SensorSystemVisual(); s._systemType = BaseSystem.SystemType.SensorInfrared; break;
                    case "Periscope":       s = new SensorSystemVisual(); s._systemType = BaseSystem.SystemType.SensorPeriscope; break;
                    case "Radar":           s = new SensorSystemRadar(); break;
                    case "Sonar":           s = new SensorSystemSonar(); break;
                    case "ESM":             s = new SensorSystemESM(); break;
                    case "ECM":             s = new SensorSystemECM(); break;
                    case "MAD":             s = new SensorSystemMAD(); break;
                    case "LaserDesignator": s = new SensorSystemLaserDesignator(); break;
                    default:
                        FlightDeckOpsDebug.Diag("FlightDeckOps: 未知传感器类型 '" + type + "'（" + section + "），跳过");
                        return false;
                }

                s.LoadFromInI(ini, section, obp);
                if (obp._systems != null) obp._systems.Add(s);
                obp._sensorSystems.Add(s);
                if (obp._systemsDictionary != null && !obp._systemsDictionary.ContainsKey(section))
                    obp._systemsDictionary.Add(section, s);
                if (s is SensorSystemSonar sonar && obp._sonarSystems != null) obp._sonarSystems.Add(sonar);

                try { s.init(); } catch (Exception e) { FlightDeckOpsDebug.Diag("  传感器 init 异常: " + e.Message); }
                try { s.Sensor?.Subscribe(obp._plottingTable); } catch { /* 非致命 */ }

                FlightDeckOpsDebug.Diag("FlightDeckOps: 补上传感器 " + section + "（" + type + "）");
                return true;
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: 补传感器 " + section + " 失败: " + e.Message);
                return false;
            }
        }

        /// <summary>把某个传感器从各项登记里摘掉并失效（原版没有这条路径，mod 自己维护）。</summary>
        private static bool RemoveSensor(ObjectBaseParameters obp, string section, int index)
        {
            try
            {
                SensorSystem target = null;
                foreach (var s in obp._sensorSystems)
                {
                    if (s != null && string.Equals(s._sectionName, section, StringComparison.OrdinalIgnoreCase))
                    { target = s; break; }
                }
                if (target == null) return false;

                try { target.Inoperable.Value = true; } catch { }
                try { target.IsOn.Value = false; } catch { }
                try { target.MakeInoperable(); } catch { }

                if (obp._sensorSystems != null) obp._sensorSystems.Remove(target);
                if (obp._systems != null) obp._systems.Remove(target);
                if (obp._systemsDictionary != null) obp._systemsDictionary.Remove(section);
                if (target is SensorSystemECM ecm && obp._ecmSystems != null) obp._ecmSystems.Remove(ecm);
                if (target is SensorSystemSonar sonar)
                {
                    if (obp._sonarSystems != null) obp._sonarSystems.Remove(sonar);
                    if (obp._activeSonarSystems != null) obp._activeSonarSystems.Remove(sonar);
                }

                FlightDeckOpsDebug.Diag("FlightDeckOps: 摘掉传感器 " + section + "（第 " + index + " 号）");
                return true;
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Warn("FlightDeckOps: 摘传感器 " + section + " 失败: " + e.Message);
                return false;
            }
        }

        /// <summary>只对本次新增的 system 调 init()。原版对老 system 重复 init 会重复注册事件。</summary>
        private static void InitNewSystems(ObjectBaseParameters obp, int fromIndex)
        {
            if (obp._systems == null) return;
            for (int i = fromIndex; i < obp._systems.Count; i++)
            {
                var s = obp._systems[i];
                if (s == null) continue;
                try { s.init(); }
                catch (Exception e)
                {
                    FlightDeckOpsDebug.Diag("FlightDeckOps: system.init() 失败 " + s._sectionName + ": " + e.Message);
                }
            }
        }

        /// <summary>
        /// 新增武器的碰撞体 → hitbox / 舱段映射。
        /// 照抄 ObjectsManager.SetFinalSettings 里的那段循环，但只遍历新增的 system。
        /// </summary>
        private static void MapColliders(ObjectBase obj, ObjectBaseParameters obp, int fromIndex)
        {
            try
            {
                if (obp._systems == null) return;

                var compartments = obj.Compartments;
                float num = 0f, num2 = 0f;
                if (compartments != null)
                {
                    var b = compartments.getBounds();
                    num = b.center.z - b.min.z;
                    num2 = b.size.z;
                }

                for (int si = fromIndex; si < obp._systems.Count; si++)
                {
                    var system = obp._systems[si];
                    if (system == null || system._colliderNames == null) continue;

                    foreach (string colliderName in system._colliderNames)
                    {
                        if (colliderName == null) continue;
                        float num3 = -1f, num4 = -1f;

                        if (obp._hitboxDictionary != null && obp._hitboxDictionary.ContainsKey(colliderName))
                        {
                            var hitBox = obp._hitboxDictionary[colliderName];
                            num3 = hitBox._position.z;
                            num4 = hitBox._scale.z;
                            if (system._colliders != null && !system._colliders.Contains(hitBox)) system._colliders.Add(hitBox);
                        }
                        else if (obp._meshCollidersNames != null && obp._meshCollidersNames.ContainsKey(colliderName))
                        {
                            var meshCollider = obp._meshCollidersNames[colliderName];
                            num3 = meshCollider.transform.localPosition.z;
                            num4 = meshCollider.bounds.size.z;
                            if (system._meshColliders != null && !system._meshColliders.Contains(meshCollider)) system._meshColliders.Add(meshCollider);
                        }

                        if (compartments == null || !(num4 > 0f)) continue;

                        system._compartmentIndexMax = 1 + compartments._compartmentsCount
                            - Mathf.CeilToInt(5f * (num + num3 - num4 / 2f) / num2);
                        if (system._compartmentIndexMax < 1) system._compartmentIndexMax = 1;
                        if (system._compartmentIndexMax > compartments._compartmentsCount) system._compartmentIndexMax = compartments._compartmentsCount;

                        system._compartmentIndexMin = 1 + compartments._compartmentsCount
                            - Mathf.CeilToInt(5f * (num + num3 + num4 / 2f) / num2);
                        if (system._compartmentIndexMin < 1) system._compartmentIndexMin = 1;
                        if (system._compartmentIndexMin > compartments._compartmentsCount) system._compartmentIndexMin = compartments._compartmentsCount;

                        for (int ci = system._compartmentIndexMin - 1; ci < system._compartmentIndexMax; ci++)
                        {
                            var list = compartments._systemCompartments[ci]._listOfSystems;
                            if (!list.Contains(system)) list.Add(system);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: MapColliders 异常（非致命）: " + e.Message);
            }
        }

        /// <summary>重算最大油量与航程（照抄 AircraftLoader.ApplyLoadoutInfluences，基值用出库快照）。</summary>
        private static void RecomputeFuelRange(DeckOpsAircraft entry, Aircraft ac)
        {
            if (entry == null || ac == null || ac.Ap == null) return;
            try
            {
                var ap = ac.Ap;
                if (!entry.SnapTaken) return;

                ap._defaultMaxFuel = entry.SnapDefaultMaxFuel;
                ap._defaultMaxRangeInKm = entry.SnapDefaultMaxRangeInKm;
                ap._maxFuel = ap._defaultMaxFuel + ap._loadoutFuel;
                ap._maxRangeInKm = ap._defaultMaxFuel > 0f
                    ? ap._maxFuel * ap._defaultMaxRangeInKm / ap._defaultMaxFuel
                    : ap._defaultMaxRangeInKm;

                if (ap._currentFuelMass > ap._maxFuel) ap._currentFuelMass = ap._maxFuel;

                FlightDeckOpsDebug.Diag("FlightDeckOps: 重算油量 maxFuel=" + ap._maxFuel.ToString("0.#")
                    + " maxRange=" + ap._maxRangeInKm.ToString("0.#"));
            }
            catch (Exception e)
            {
                FlightDeckOpsDebug.Diag("FlightDeckOps: RecomputeFuelRange 异常: " + e.Message);
            }
        }

        /// <summary>整备区用：解析玩家选定的挂载（**允许是 Empty**）。</summary>
        internal static Loadout ResolveLoadout(DeckOpsAircraft entry)
        {
            try
            {
                var vt = entry.VehicleType;
                if (vt == null || vt._loadouts == null) return null;
                if (entry.LoadoutIndex < 0 || entry.LoadoutIndex >= vt._loadouts.Count) return null;
                return vt._loadouts[entry.LoadoutIndex];
            }
            catch { return null; }
        }
    }

    /// <summary>
    /// **装载弹药时把"父坐标"转正**（用户 2026-10-14："你能不能给弹药的父坐标也转个同样的角度，
    /// 这样整备时就不用瞬移了"）。
    ///
    /// 原版 `WeaponSystemHardpoint.createAmmunitionObjectInstance` 的最后三句是：
    /// ```csharp
    /// zero = stationParent.transform.position - _baseObject.transform.position;   // 世界位移
    /// gameObject.transform.localPosition = spawnPosition - zero;                   // 当本地位移用
    /// ```
    /// 只有在"挂点父级相对机体**没有旋转**"时才正确。甲板停放的飞机那份地面仰角是
    /// `DeckOpsMove.SettleGroundPitch` 写在**子模型**上的（机体是平的），父级相对机体转了 R
    /// ⇒ `zero` 被多转了 R，弹药跟着偏。
    ///
    /// 以前的办法是装载前把子模型**转平**、装完转回来（屏幕上看不见，但确实动了模型）。
    /// 这里**一个物体都不动**，只在算完之后把那一项补回来。推导：
    /// 设 R＝父级相对机体的旋转、pivot＝`_onGroundPivot`（机体世界系）：
    /// ```
    /// zero     = 父级当前世界位置 − 机体世界位置
    /// zeroRest = R⁻¹·(父级当前世界位置 − pivot) + (pivot − 机体世界位置)   // ＝静止时的位移
    /// 正确值 localPosition = spawnPosition − zeroRest = 原值 + (zero − zeroRest)
    /// ```
    /// 挂点父级没被转过时（`PitchFixActive` 为假，或父级是 `_mountObject` 这种跟着机体走的）
    /// `zero == zeroRest` ⇒ 补 0，**不影响别的机型/别的路径**。
    /// （容器走 `LoadWeaponContainerObject`，它用 `SetParent(x)` 的 `worldPositionStays` 保留世界坐标，
    /// 本来就没这个毛病，所以不用管。）
    /// </summary>
    [HarmonyPatch(typeof(WeaponSystemHardpoint), "createAmmunitionObjectInstance")]
    internal static class DeckOpsAmmoParentFixPatch
    {
        [HarmonyPostfix]
        private static void Postfix(WeaponSystemHardpoint __instance, GameObject __result, GameObject stationParent)
        {
            try
            {
                if (__result == null || !DeckOpsRearm.PitchFixActive) return;
                float rel = DeckOpsRearm.PitchFixRel;
                if (float.IsNaN(rel) || Mathf.Abs(rel) < 0.05f) return;
                if (__instance == null || __instance._baseObject == null) return;

                var tp = __result.transform;
                if (tp == null) return;
                var body = __instance._baseObject.transform;
                var obp = __instance._baseObject._obp;
                if (body == null || obp == null) return;

                var before = tp.rotation.eulerAngles;
                var parent = stationParent != null ? stationParent.transform : tp.parent;
                Vector3 pivotW = body.TransformPoint(obp._onGroundPivot);
                Quaternion R = Quaternion.AngleAxis(rel, body.right);

                // 先看**挂点父级自己有没有跟着子模型俯仰**：
                //   机型 ini 里的 `StationNParent=Wing_L` 在模型里未必找得到（`_objectsDictionary.ContainsKey`
                //   查不到就回落 `_mountObject` ⇒ 实测名字是 "Hardpoint Dummy Weapon Mount"），
                //   那种节点挂在 **root** 下、**不跟**子模型一起倾斜。
                float parentRel = 0f;
                if (parent != null)
                    try { parentRel = Utils.AngleOffAroundAxis(parent.forward, body.forward, body.right); } catch { parentRel = 0f; }
                bool parentFollows = Mathf.Abs(parentRel) >= Mathf.Abs(rel) * 0.5f;

                if (!parentFollows)
                {
                    // ★ 用户 2026-10-16："机体俯仰，所以弹药的位置**应该是相对机体不变的**"。
                    //   父级不跟转 ⇒ 必须把**整枚弹绕 pivot 转 R**（位置和朝向一起转），
                    //   这样它在**机体系**里的坐标分毫不变，只是跟着机身一起斜 ——
                    //   这正是"rockeye 相对机身的位置和水平时该在的位置不一样"的修法。
                    tp.position = R * (tp.position - pivotW) + pivotW;
                }
                else
                {
                    // 父级本来就跟着子模型转 ⇒ 位置自动跟着，只剩原版
                    // `localPosition = spawnPosition - zero` 把**世界**位移当**局部**位移用的那点差要补。
                    Quaternion rinv = Quaternion.AngleAxis(-rel, body.right);
                    Vector3 zero = parent.position - body.position;
                    Vector3 zeroRest = rinv * (parent.position - pivotW) + (pivotW - body.position);
                    tp.localPosition = tp.localPosition + (zero - zeroRest);
                }

                // 朝向：同样跟着机体俯仰（世界系左乘，**不动**弹自己的 StationNRotation 偏移）
                tp.rotation = R * tp.rotation;

                // 诊断：把"改之前/改之后"的朝向都打出来 —— 用来分辨"哪些弹药本来就不沿机体轴"
                // （即 ini 里带 `<弹>Rotations` / `StationNRotation` 偏移的那几枚）以及它们转得对不对。
                FlightDeckOpsDebug.Diag("FlightDeckOps: [装载] 修正弹药姿态 " + __result.name
                    + " 挂点父级=" + (parent != null ? parent.name : "null")
                    + " 父级跟转=" + (parentFollows ? "是" : "否") + " rel=" + rel.ToString("0.##") + "° 朝向 "
                    + before.ToString("0.#") + " -> " + tp.rotation.eulerAngles.ToString("0.#"));
            }
            catch { /* 忽略：修不了就保持原版行为 */ }
        }
    }

    /// <summary>
    /// **空机变体把 OECM 传感器摘掉时，先给飞机补上"停机实例"**
    /// （用户 2026-10-17："从甲板整备起飞的电子战飞机，地图上没有 OECM 范围"）。
    ///
    /// 为什么必须挂在 `loadSensorSystems` 上（而不是出库后补）：见
    /// <see cref="DeckOpsRearm.EnsureEcmStubs"/> 的注释 —— 地图的 `MapUnitViewModel` 是在
    /// `createAircraft → SetFinalSettings → UpdateOwnPlottingState` 那一刻**一次性**挑 ECM 实例的，
    /// 挑不到就再也不会建干扰锥。这里补的实例不 `init()`，由 `createAircraft` 随后统一 init。
    /// </summary>
    [HarmonyPatch(typeof(ObjectBaseLoader), "loadSensorSystems")]
    internal static class DeckOpsOecmSensorStubPatch
    {
        [HarmonyPostfix]
        private static void Postfix(ObjectBase obj, ObjectBaseParameters obp, IniHandler ini)
        {
            try
            {
                if (obj == null || obp == null) return;
                DeckOpsRearm.EnsureEcmStubs(obp, ini);
            }
            catch { /* 忽略：补不了就按原版空机走 */ }
        }
    }
}
