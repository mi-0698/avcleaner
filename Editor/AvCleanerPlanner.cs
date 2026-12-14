using System;
using System.Collections.Generic;
using System.Linq;
using VRC.SDK3.Avatars.ScriptableObjects;

namespace AvCleaner.Editor
{
    public static class AvCleanerPlanner
    {
        // Built-in parameters that are typically used purely as guards (e.g. IsLocal == true && MyToggle == true),
        // rather than as primary animation drivers like GestureLeft or Viseme.
        private static readonly HashSet<string> GuardOnlyBuiltInParams = new HashSet<string>(StringComparer.Ordinal)
        {
            "IsLocal",
            "PreviewMode",
            "IsAnimatorEnabled"
        };

        public static DeletionPlan BuildPlan(AvatarAnalysisResult analysis, AvCleanerOptions options)
        {
            var plan = new DeletionPlan();
            if (analysis == null || analysis.MenuTreeRoot == null) return plan;

            plan.CurrentSyncedBits = analysis.CurrentSyncedBits;

            // 1. Collect explicitly marked menus and their descendants
            CollectMenuRemovals(analysis.MenuTreeRoot, plan);

            // 2. Optionally auto-prune submenus whose children are all removed
            if (options != null && options.AutoPruneEmptySubMenus)
            {
                AutoPruneEmptySubMenus(analysis.MenuTreeRoot, plan);
            }

            // 3. Determine initial parameter removals and protected shared parameters
            var paramRemovalReasons = new Dictionary<string, (RemovalReason reason, string text)>(StringComparer.Ordinal);
            var layerRemovalReasons = new Dictionary<string, (RemovalReason reason, string text)>(StringComparer.Ordinal);

            foreach (var rec in analysis.ParameterList)
            {
                var removedMenuIds = rec.UsedByMenuIds.Where(id => plan.AllRemovedMenuIds.Contains(id)).ToList();
                var keptMenuIds = rec.UsedByMenuIds.Where(id => !plan.AllRemovedMenuIds.Contains(id)).ToList();

                if (removedMenuIds.Count > 0)
                {
                    if (keptMenuIds.Count == 0 && !rec.IsExternalProtected)
                    {
                        var deletedNames = removedMenuIds
                            .Select(id => analysis.MenuNodesById.TryGetValue(id, out var n) ? n.Name : id)
                            .Distinct()
                            .Take(3);
                        paramRemovalReasons[rec.Name] = (
                            RemovalReason.MenuLinked,
                            $"メニュー連動: {string.Join(", ", deletedNames)}"
                        );
                    }
                    else
                    {
                        var notice = new SharedParameterNotice
                        {
                            Parameter = rec,
                            DeletedMenuNames = removedMenuIds
                                .Select(id => analysis.MenuNodesById.TryGetValue(id, out var n) ? n.Name : id)
                                .Distinct()
                                .ToList()
                        };

                        if (keptMenuIds.Count > 0)
                        {
                            var keptNames = keptMenuIds
                                .Select(id => analysis.MenuNodesById.TryGetValue(id, out var n) ? n.Name : id)
                                .Distinct()
                                .Take(4);
                            notice.KeptByReasons.Add($"維持メニュー: {string.Join(", ", keptNames)}");
                        }
                        if (rec.IsBuiltIn)
                        {
                            notice.KeptByReasons.Add("VRChatビルトイン");
                        }
                        if (rec.IsDynamics)
                        {
                            notice.KeptByReasons.Add($"Dynamics ({string.Join(", ", rec.DynamicsSources.Take(2))})");
                        }

                        plan.ProtectedSharedParameters.Add(notice);
                    }
                }
                else if (rec.ManualDeleteUnused && !rec.IsExternalProtected && keptMenuIds.Count == 0)
                {
                    paramRemovalReasons[rec.Name] = (
                        RemovalReason.UnusedManual,
                        $"未使用パラメーター ({FormatUnusedKind(rec.UnusedKind)})"
                    );
                }
            }

            // Add manually selected layers
            foreach (var layer in analysis.AllLayers)
            {
                if (layer.ManualDelete && !layer.ForceKeep)
                {
                    layerRemovalReasons[layer.Id] = (
                        RemovalReason.UnusedManual,
                        $"手動選択 ({FormatLayerCategory(layer.Category)})"
                    );
                }
            }

            // 4. Fixed-point propagation:
            //    - Layers whose controlling parameters are all being deleted -> mark layer removed
            //    - Parameters solely driven by removed layers (ParameterDriver chains) -> mark param removed
            bool changed = true;
            int safetyIterations = 0;
            while (changed && safetyIterations++ < 64)
            {
                changed = false;

                // 4a. Check Layers
                foreach (var layer in analysis.AllLayers)
                {
                    if (layer.ForceKeep) continue; // User explicitly protected this layer
                    if (layerRemovalReasons.ContainsKey(layer.Id)) continue;
                    if (layer.ReferencedParameters.Count == 0) continue; // Never auto-delete constant/parameterless layers

                    // Shared Direct BlendTree layers are pruned branch-by-branch first (and only removed whole if all branches die)
                    if (layer.IsSharedDirectBlendTreeLayer) continue;

                    var deletedRefs = new List<string>();
                    var keptBlockingRefs = new List<string>();

                    foreach (var pName in layer.ReferencedParameters)
                    {
                        if (paramRemovalReasons.ContainsKey(pName))
                        {
                            deletedRefs.Add(pName);
                        }
                        else if (!GuardOnlyBuiltInParams.Contains(pName))
                        {
                            keptBlockingRefs.Add(pName);
                        }
                    }

                    if (deletedRefs.Count > 0 && keptBlockingRefs.Count == 0)
                    {
                        bool anyDriverChain = deletedRefs.All(p =>
                            paramRemovalReasons.TryGetValue(p, out var r) && r.reason == RemovalReason.DriverChainLinked);
                        var reason = anyDriverChain ? RemovalReason.DriverChainLinked : RemovalReason.MenuLinked;
                        layerRemovalReasons[layer.Id] = (
                            reason,
                            $"パラメーター削除に連動: {string.Join(", ", deletedRefs.Take(3))}"
                        );
                        changed = true;
                    }
                }

                // 4b. Check ParameterDriver chains: parameters written ONLY by now-removed layers
                foreach (var rec in analysis.ParameterList)
                {
                    if (paramRemovalReasons.ContainsKey(rec.Name)) continue;
                    if (rec.IsExternalProtected) continue;
                    if (rec.DrivenByLayerIds.Count == 0) continue;

                    bool keptByMenu = rec.UsedByMenuIds.Any(id => !plan.AllRemovedMenuIds.Contains(id));
                    if (keptByMenu) continue;

                    bool allDriversRemoved = rec.DrivenByLayerIds.All(lid => layerRemovalReasons.ContainsKey(lid));
                    if (allDriversRemoved)
                    {
                        paramRemovalReasons[rec.Name] = (
                            RemovalReason.DriverChainLinked,
                            "削除レイヤーのParameterDriver連鎖"
                        );
                        changed = true;
                    }
                }
            }

            // 5. Evaluate Direct BlendTree branches (for remaining layers & MA MergeBlendTrees)
            foreach (var layer in analysis.AllLayers)
            {
                if (layer.ForceKeep) continue;
                if (layerRemovalReasons.ContainsKey(layer.Id)) continue;
                if (layer.DirectBlendTreeBranches.Count == 0) continue;

                var deadBranches = new List<DirectBlendTreeBranchInfo>();
                foreach (var br in layer.DirectBlendTreeBranches)
                {
                    if (br.ForceKeep) continue;
                    var brParams = br.AllParameters;
                    if (brParams.Count == 0) continue;

                    bool directParamRemoved = !string.IsNullOrEmpty(br.DirectBlendParameter) &&
                                              paramRemovalReasons.ContainsKey(br.DirectBlendParameter);
                    bool allParamsRemoved = brParams.All(p =>
                        paramRemovalReasons.ContainsKey(p) || GuardOnlyBuiltInParams.Contains(p));

                    if (directParamRemoved || allParamsRemoved)
                    {
                        deadBranches.Add(br);
                    }
                }

                if (deadBranches.Count == 0) continue;

                // If EVERY branch in this DBT layer is dead and no non-DBT parameter keeps it alive -> remove entire layer!
                bool allBranchesDead = deadBranches.Count == layer.DirectBlendTreeBranches.Count;
                bool hasKeptNonDbtParam = layer.ReferencedParameters.Any(p =>
                    !paramRemovalReasons.ContainsKey(p) && !GuardOnlyBuiltInParams.Contains(p));

                if (allBranchesDead && !hasKeptNonDbtParam && layer.StateCount <= 1)
                {
                    layerRemovalReasons[layer.Id] = (
                        RemovalReason.MenuLinked,
                        "Direct BlendTree内の全ブランチが削除対象"
                    );
                }
                else
                {
                    foreach (var br in deadBranches)
                    {
                        string pLabel = !string.IsNullOrEmpty(br.DirectBlendParameter)
                            ? br.DirectBlendParameter
                            : string.Join(", ", br.NestedParameters.Take(2));
                        var entry = new DbtBranchRemovalEntry
                        {
                            Branch = br,
                            ReasonText = $"DBTパラメーター削除に連動: {pLabel}"
                        };
                        EvaluateBranchSafety(entry);
                        plan.DbtBranchesToRemove.Add(entry);
                    }
                }
            }

            // MA MergeBlendTree DBT branches
            foreach (var mbt in analysis.MergeBlendTrees)
            {
                foreach (var br in mbt.DirectBranches)
                {
                    if (br.ForceKeep) continue;
                    var brParams = br.AllParameters;
                    if (brParams.Count == 0) continue;

                    bool directParamRemoved = !string.IsNullOrEmpty(br.DirectBlendParameter) &&
                                              paramRemovalReasons.ContainsKey(br.DirectBlendParameter);
                    bool allParamsRemoved = brParams.All(p =>
                        paramRemovalReasons.ContainsKey(p) || GuardOnlyBuiltInParams.Contains(p));

                    if (directParamRemoved || allParamsRemoved)
                    {
                        string pLabel = !string.IsNullOrEmpty(br.DirectBlendParameter)
                            ? br.DirectBlendParameter
                            : string.Join(", ", br.NestedParameters.Take(2));
                        var entry = new DbtBranchRemovalEntry
                        {
                            Branch = br,
                            ReasonText = $"MA MergeBlendTree ブランチ削除: {pLabel}"
                        };
                        EvaluateBranchSafety(entry);
                        plan.DbtBranchesToRemove.Add(entry);
                    }
                }
            }

            // 6. Detect Shared Layers that reference a removed parameter AND a kept parameter (warn user)
            var removedBranchIds = new HashSet<string>(plan.DbtBranchesToRemove.Select(b => b.Branch.Id), StringComparer.Ordinal);
            foreach (var layer in analysis.AllLayers)
            {
                if (layerRemovalReasons.ContainsKey(layer.Id)) continue;

                var delParams = layer.ReferencedParameters.Where(p => paramRemovalReasons.ContainsKey(p)).ToList();
                if (delParams.Count == 0) continue;

                // If every removed param in this layer is already cleanly handled by DBT branch removal, skip warning
                if (layer.IsSharedDirectBlendTreeLayer)
                {
                    var remainingBranchParams = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var br in layer.DirectBlendTreeBranches)
                    {
                        if (removedBranchIds.Contains(br.Id)) continue;
                        foreach (var bp in br.AllParameters) remainingBranchParams.Add(bp);
                    }
                    delParams = delParams.Where(p => remainingBranchParams.Contains(p)).ToList();
                    if (delParams.Count == 0) continue;
                }

                var keptParams = layer.ReferencedParameters
                    .Where(p => !paramRemovalReasons.ContainsKey(p) && !GuardOnlyBuiltInParams.Contains(p))
                    .ToList();

                plan.SharedLayersKept.Add(new SharedLayerNotice
                {
                    Layer = layer,
                    DeletedParameters = delParams,
                    KeptParameters = keptParams
                });
            }

            // 7. Populate final plan lists & summary counts
            foreach (var kvp in paramRemovalReasons.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (!analysis.Parameters.TryGetValue(kvp.Key, out var rec)) continue;
                plan.ParametersToRemove.Add(new ParameterRemovalEntry
                {
                    Parameter = rec,
                    Reason = kvp.Value.reason,
                    ReasonText = kvp.Value.text
                });
                plan.RemovedParameterNames.Add(rec.Name);
                plan.RemovedSyncedBits += rec.EffectiveSyncedBitCost;
                if (rec.InVrcExpressionParams) plan.RemovedVrcExpressionParamsCount++;
                plan.RemovedMaParamsCount += rec.MaEntries.Count;
                plan.RemovedAnimatorParamsCount += rec.AnimatorDefinitions.Count;
            }

            foreach (var layer in analysis.AllLayers)
            {
                if (layerRemovalReasons.TryGetValue(layer.Id, out var info))
                {
                    var entry = new LayerRemovalEntry
                    {
                        Layer = layer,
                        Reason = info.reason,
                        ReasonText = info.text
                    };
                    EvaluateLayerSafety(entry);
                    plan.LayersToRemove.Add(entry);
                    plan.RemovedLayerIds.Add(layer.Id);
                }
            }

            // Compute affected assets/components counts
            var affectedMenus = new HashSet<VRCExpressionsMenu>();
            var affectedMaObjects = new HashSet<UnityEngine.Object>();

            foreach (var m in plan.MenusToRemove.Concat(plan.AutoPrunedSubMenus))
            {
                if (m.SourceKind == MenuNodeSourceKind.VrcControl && m.SourceMenuAsset != null)
                {
                    affectedMenus.Add(m.SourceMenuAsset);
                }
#if AVCLEANER_MODULAR_AVATAR
                if (m.MaMenuItem != null) affectedMaObjects.Add(m.MaMenuItem);
                if (m.MaInstaller != null && m.SourceKind == MenuNodeSourceKind.MaMenuInstaller) affectedMaObjects.Add(m.MaInstaller);
                if (m.MaMenuGroup != null) affectedMaObjects.Add(m.MaMenuGroup);
#endif
            }

            foreach (var pe in plan.ParametersToRemove)
            {
#if AVCLEANER_MODULAR_AVATAR
                foreach (var ma in pe.Parameter.MaEntries)
                {
                    if (ma.Component != null) affectedMaObjects.Add(ma.Component);
                }
#endif
            }

            var affectedControllers = new HashSet<UnityEditor.Animations.AnimatorController>();
            foreach (var lr in plan.LayersToRemove)
            {
                if (lr.Layer.ControllerInfo?.Controller != null)
                {
                    affectedControllers.Add(lr.Layer.ControllerInfo.Controller);
                }
            }
            foreach (var br in plan.DbtBranchesToRemove)
            {
                if (br.Branch.OwnerLayer?.ControllerInfo?.Controller != null)
                {
                    affectedControllers.Add(br.Branch.OwnerLayer.ControllerInfo.Controller);
                }
#if AVCLEANER_MODULAR_AVATAR
                if (br.Branch.OwnerMergeBlendTree?.Component != null)
                {
                    affectedMaObjects.Add(br.Branch.OwnerMergeBlendTree.Component);
                }
#endif
            }
            foreach (var pe in plan.ParametersToRemove)
            {
                foreach (var def in pe.Parameter.AnimatorDefinitions)
                {
                    if (def.ControllerInfo?.Controller != null)
                    {
                        affectedControllers.Add(def.ControllerInfo.Controller);
                    }
                }
            }

            plan.AffectedVrcMenusCount = affectedMenus.Count;
            plan.AffectedControllersCount = affectedControllers.Count;
            plan.AffectedMaComponentsCount = affectedMaObjects.Count;

            return plan;
        }

        private static void CollectMenuRemovals(MenuItemNode node, DeletionPlan plan)
        {
            if (node == null) return;

            if (!node.IsVirtualContainer && node.MarkedForDeletion)
            {
                plan.MenusToRemove.Add(node);
                foreach (var desc in node.EnumerateSelfAndDescendants())
                {
                    plan.AllRemovedMenuIds.Add(desc.Id);
                }
                return; // Children are already covered by this parent removal
            }

            foreach (var child in node.Children)
            {
                CollectMenuRemovals(child, plan);
            }
        }

        private static bool AutoPruneEmptySubMenus(MenuItemNode node, DeletionPlan plan)
        {
            if (node == null) return false;
            if (plan.AllRemovedMenuIds.Contains(node.Id)) return true;

            if (node.Children.Count == 0)
            {
                return false;
            }

            bool allChildrenRemoved = true;
            foreach (var child in node.Children)
            {
                bool childRemoved = AutoPruneEmptySubMenus(child, plan);
                if (!childRemoved)
                {
                    allChildrenRemoved = false;
                }
            }

            if (allChildrenRemoved && !node.IsVirtualContainer)
            {
                // Only prune container/submenu nodes if they don't also carry a direct non-submenu parameter toggle of their own
                bool isSubmenuLike = node.ControlType == VRCExpressionsMenu.Control.ControlType.SubMenu ||
                                     node.SourceKind == MenuNodeSourceKind.MaMenuInstaller ||
                                     node.SourceKind == MenuNodeSourceKind.MaMenuGroup;
                if (isSubmenuLike)
                {
                    plan.AutoPrunedSubMenus.Add(node);
                    plan.AllRemovedMenuIds.Add(node.Id);
                    return true;
                }
            }

            return false;
        }

        public static void EvaluateLayerSafety(LayerRemovalEntry entry)
        {
            var layer = entry.Layer;
            if (layer == null) return;

            var safety = LayerDeleteSafety.Safe;
            var notes = entry.SafetyNotes;
            notes.Clear();

            if (layer.TargetedByLayerControl)
            {
                safety = LayerDeleteSafety.Caution;
                notes.Add("他レイヤーの VRCAnimatorLayerControl から参照されています");
            }
            if (layer.LayerIndex == 0 && !layer.ControllerInfo.IsModularAvatar)
            {
                safety = LayerDeleteSafety.Caution;
                notes.Add("Layer 0 (ベースレイヤー) です。他レイヤーへの影響を確認してください");
            }
            if (layer.Category == LayerCategory.BuiltInOrDynamics || layer.Category == LayerCategory.ConstantNoParameter)
            {
                safety = LayerDeleteSafety.Caution;
                notes.Add("ビルトイン / 揺れ物 / 常時再生レイヤーが手動選択されています");
            }

            if (layer.Impact != null)
            {
                if (layer.Impact.SpecialBehaviours.Count > 0)
                {
                    if (safety == LayerDeleteSafety.Safe) safety = LayerDeleteSafety.Review;
                    notes.Add("VRC特殊制御 (ParameterDriver / Tracking / Audio 等) を含みます");
                }
                if (layer.Impact.OtherAnimatedSummaries.Count > 0)
                {
                    if (safety == LayerDeleteSafety.Safe) safety = LayerDeleteSafety.Review;
                    notes.Add("Transform / コンポーネント / ボーン等の制御を含みます");
                }
                if (layer.Impact.Clips.Count >= 5)
                {
                    if (safety == LayerDeleteSafety.Safe) safety = LayerDeleteSafety.Review;
                    notes.Add($"AnimationClip を {layer.Impact.Clips.Count} 個使用する複合レイヤーです");
                }
            }

            if (notes.Count == 0)
            {
                notes.Add("削除予定のパラメーターのみを参照する独立レイヤーです（他メニュー・揺れ物への参照なし）");
            }

            entry.Safety = safety;
        }

        public static void EvaluateBranchSafety(DbtBranchRemovalEntry entry)
        {
            var br = entry.Branch;
            if (br == null) return;

            var safety = LayerDeleteSafety.Safe;
            var notes = entry.SafetyNotes;
            notes.Clear();

            if (br.Impact != null && br.Impact.OtherAnimatedSummaries.Count > 0)
            {
                safety = LayerDeleteSafety.Review;
                notes.Add("Transform / コンポーネント等の制御を含みます");
            }

            if (notes.Count == 0)
            {
                notes.Add("削除予定のパラメーターに紐づく Direct BlendTree の1ブランチのみ削除します（他ブランチは維持）");
            }

            entry.Safety = safety;
        }

        public static string FormatSafetyLabel(LayerDeleteSafety safety)
        {
            switch (safety)
            {
                case LayerDeleteSafety.Safe: return "安全";
                case LayerDeleteSafety.Review: return "確認推奨";
                case LayerDeleteSafety.Caution: return "要注意";
                default: return safety.ToString();
            }
        }

        public static string FormatUnusedKind(UnusedParameterKind kind)
        {
            switch (kind)
            {
                case UnusedParameterKind.CompletelyOrphan: return "完全孤立 (参照ゼロ)";
                case UnusedParameterKind.ParamsOnlyNotInAnimator: return "Animator未参照";
                case UnusedParameterKind.AnimatorOnlyNoDriver: return "メニュー未参照 (制御元なし)";
                default: return "使用中";
            }
        }

        public static string FormatLayerCategory(LayerCategory cat)
        {
            switch (cat)
            {
                case LayerCategory.MenuControlled: return "メニュー連動";
                case LayerCategory.BuiltInOrDynamics: return "ビルトイン / 揺れ物";
                case LayerCategory.ConstantNoParameter: return "常時再生 (引数なし)";
                case LayerCategory.DriverControlled: return "ParameterDriver連動";
                case LayerCategory.UnusedNoSource: return "未使用 (制御元なし)";
                case LayerCategory.EmptyLayer: return "空レイヤー";
                default: return cat.ToString();
            }
        }
    }
}
