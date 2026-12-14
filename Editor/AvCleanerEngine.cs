using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Avatars.ScriptableObjects;
using VRC.SDKBase;
#if AVCLEANER_MODULAR_AVATAR
using nadena.dev.modular_avatar.core;
#endif

namespace AvCleaner.Editor
{
    public class AvCleanerApplyReport
    {
        public bool Success;
        public string OutputFolder;
        public VRCAvatarDescriptor TargetDescriptor;
        public int MenusModified;
        public int ControlsRemoved;
        public int ExpressionParamsRemoved;
        public int MaParamsRemoved;
        public int ControllersModified;
        public int LayersRemoved;
        public int DbtBranchesRemoved;
        public int AnimatorParamsRemoved;
        public int LayerControlsRemapped;
        public int MaComponentsAffected;
        public List<string> CreatedAssetPaths = new List<string>();
        public List<string> Logs = new List<string>();
        public List<string> Warnings = new List<string>();
    }

    public static class AvCleanerEngine
    {
        public static AvCleanerApplyReport Apply(
            AvatarAnalysisResult analysis,
            DeletionPlan plan,
            AvCleanerOptions options)
        {
            var report = new AvCleanerApplyReport();
            if (analysis == null || analysis.AvatarDescriptor == null || plan == null || !plan.HasAnyWork)
            {
                report.Warnings.Add("適用対象がありません。");
                return report;
            }

            options = options ?? new AvCleanerOptions();
            bool cloneMode = options.ApplyMode == ApplyMode.CloneAssetsSafe;

            Undo.IncrementCurrentGroup();
            int undoGroup = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName("AvCleaner: Clean Avatar");

            try
            {
                var origDescriptor = analysis.AvatarDescriptor;
                var targetDescriptor = origDescriptor;

                // Optional: Duplicate avatar in scene first
                if (options.DuplicateAvatarInScene)
                {
                    var clonedGo = UnityEngine.Object.Instantiate(origDescriptor.gameObject, origDescriptor.transform.parent);
                    clonedGo.name = $"{origDescriptor.gameObject.name}_Cleaned";
                    Undo.RegisterCreatedObjectUndo(clonedGo, "AvCleaner: Duplicate Avatar");

                    Undo.RecordObject(origDescriptor.gameObject, "AvCleaner: Deactivate Original Avatar");
                    origDescriptor.gameObject.SetActive(false);

                    targetDescriptor = clonedGo.GetComponent<VRCAvatarDescriptor>();
                    report.Logs.Add($"シーン上にアバターを複製しました: {clonedGo.name}");
                }

                report.TargetDescriptor = targetDescriptor;

                // Prepare output folder if cloning assets
                string outputFolder = null;
                if (cloneMode)
                {
                    outputFolder = CreateUniqueOutputFolder(options.OutputBaseFolder, analysis.AvatarName);
                    report.OutputFolder = outputFolder;
                    report.Logs.Add($"複製アセット出力先: {outputFolder}");
                }

                // Helper to remap a Component from original avatar to duplicated avatar (or return same if not duplicated)
                Component RemapComp(Component comp)
                {
                    if (comp == null) return null;
                    if (targetDescriptor == origDescriptor) return comp;
                    return FindMatchingComponent(origDescriptor.transform, targetDescriptor.transform, comp);
                }

                // -----------------------------------------------------------------
                // STEP 1: VRCExpressionsMenu Cleanup (with Clone & Pointer Remap)
                // -----------------------------------------------------------------
                var vrcMenuMap = ProcessVrcMenus(analysis, plan, cloneMode, outputFolder, targetDescriptor, report);

                // -----------------------------------------------------------------
                // STEP 2: Modular Avatar Menu Components Cleanup
                // -----------------------------------------------------------------
                ProcessMaMenus(analysis, plan, options, vrcMenuMap, RemapComp, report);

                // -----------------------------------------------------------------
                // STEP 3: VRCExpressionParameters Cleanup
                // -----------------------------------------------------------------
                ProcessVrcExpressionParameters(analysis, plan, cloneMode, outputFolder, targetDescriptor, report);

                // -----------------------------------------------------------------
                // STEP 4: Modular Avatar Parameters Cleanup
                // -----------------------------------------------------------------
                ProcessMaParameters(analysis, plan, RemapComp, report);

                // -----------------------------------------------------------------
                // STEP 5: AnimatorControllers Cleanup (DBT branches, Layers, LayerControl remap, Params)
                // -----------------------------------------------------------------
                ProcessAnimatorControllers(analysis, plan, options, cloneMode, outputFolder, targetDescriptor, RemapComp, report);

                // -----------------------------------------------------------------
                // STEP 6: Modular Avatar MergeBlendTrees Cleanup
                // -----------------------------------------------------------------
                ProcessMaMergeBlendTrees(analysis, plan, cloneMode, outputFolder, RemapComp, report);

                AssetDatabase.SaveAssets();
                AssetDatabase.Refresh();

                Undo.CollapseUndoOperations(undoGroup);
                report.Success = true;
            }
            catch (Exception ex)
            {
                Debug.LogException(ex);
                report.Warnings.Add($"エラーが発生しました: {ex.Message}");
                report.Success = false;
            }

            return report;
        }

        // =========================================================================
        // STEP 1: VRCExpressionsMenu
        // =========================================================================
        private static Dictionary<VRCExpressionsMenu, VRCExpressionsMenu> ProcessVrcMenus(
            AvatarAnalysisResult analysis,
            DeletionPlan plan,
            bool cloneMode,
            string outputFolder,
            VRCAvatarDescriptor targetDescriptor,
            AvCleanerApplyReport report)
        {
            var menuMap = new Dictionary<VRCExpressionsMenu, VRCExpressionsMenu>();

            // Collect control indices to delete per VRCExpressionsMenu asset
            var controlsToDeleteByMenu = new Dictionary<VRCExpressionsMenu, HashSet<int>>();
            foreach (var node in plan.MenusToRemove.Concat(plan.AutoPrunedSubMenus))
            {
                if (node.SourceKind != MenuNodeSourceKind.VrcControl || node.SourceMenuAsset == null || node.ControlIndex < 0)
                {
                    continue;
                }
                if (!controlsToDeleteByMenu.TryGetValue(node.SourceMenuAsset, out var idxSet))
                {
                    idxSet = new HashSet<int>();
                    controlsToDeleteByMenu[node.SourceMenuAsset] = idxSet;
                }
                idxSet.Add(node.ControlIndex);
            }

            if (controlsToDeleteByMenu.Count == 0)
            {
                return menuMap;
            }

            // Determine all menus that need cloning (modified menus + all ancestor menus leading to them)
            var menusToClone = new HashSet<VRCExpressionsMenu>(controlsToDeleteByMenu.Keys);
            if (cloneMode)
            {
                bool added = true;
                while (added)
                {
                    added = false;
                    foreach (var node in analysis.MenuNodesById.Values)
                    {
                        if (node.SourceMenuAsset == null || node.TargetSubMenuAsset == null) continue;
                        if (menusToClone.Contains(node.TargetSubMenuAsset) && menusToClone.Add(node.SourceMenuAsset))
                        {
                            added = true;
                        }
                    }
                }

                string menuSubFolder = EnsureSubFolder(outputFolder, "Menus");
                foreach (var origMenu in menusToClone)
                {
                    var cloned = CopyAssetIntoFolder(origMenu, menuSubFolder, report);
                    if (cloned != null)
                    {
                        menuMap[origMenu] = cloned;
                    }
                }
            }
            else
            {
                foreach (var origMenu in menusToClone)
                {
                    menuMap[origMenu] = origMenu;
                }
            }

            // Apply control removals & submenu pointer remaps
            foreach (var kvp in menuMap)
            {
                var origMenu = kvp.Key;
                var workMenu = kvp.Value;
                if (workMenu == null) continue;

                Undo.RecordObject(workMenu, "AvCleaner: Modify ExpressionsMenu");

                // Remap submenu pointers first (before index shifts)
                if (cloneMode && workMenu.controls != null)
                {
                    foreach (var ctrl in workMenu.controls)
                    {
                        if (ctrl != null && ctrl.subMenu != null && menuMap.TryGetValue(ctrl.subMenu, out var mappedSub))
                        {
                            ctrl.subMenu = mappedSub;
                        }
                    }
                }

                // Remove deleted controls in descending index order
                if (controlsToDeleteByMenu.TryGetValue(origMenu, out var idxSet) && workMenu.controls != null)
                {
                    foreach (int idx in idxSet.OrderByDescending(i => i))
                    {
                        if (idx >= 0 && idx < workMenu.controls.Count)
                        {
                            workMenu.controls.RemoveAt(idx);
                            report.ControlsRemoved++;
                        }
                    }
                }

                EditorUtility.SetDirty(workMenu);
                report.MenusModified++;
            }

            // Re-point descriptor root menu if cloned
            if (cloneMode && targetDescriptor.expressionsMenu != null &&
                menuMap.TryGetValue(targetDescriptor.expressionsMenu, out var newRootMenu))
            {
                Undo.RecordObject(targetDescriptor, "AvCleaner: Assign Cloned Root Menu");
                targetDescriptor.expressionsMenu = newRootMenu;
                EditorUtility.SetDirty(targetDescriptor);
            }

            return menuMap;
        }

        // =========================================================================
        // STEP 2: Modular Avatar Menus
        // =========================================================================
        private static void ProcessMaMenus(
            AvatarAnalysisResult analysis,
            DeletionPlan plan,
            AvCleanerOptions options,
            Dictionary<VRCExpressionsMenu, VRCExpressionsMenu> vrcMenuMap,
            Func<Component, Component> remapCompObj,
            AvCleanerApplyReport report)
        {
#if AVCLEANER_MODULAR_AVATAR
            var removedComponents = new HashSet<Component>();

            foreach (var node in plan.MenusToRemove.Concat(plan.AutoPrunedSubMenus))
            {
                if (!node.IsModularAvatar) continue;

                if (node.SourceKind == MenuNodeSourceKind.MaMenuItem && node.MaMenuItem != null)
                {
                    var targetComp = remapCompObj(node.MaMenuItem) as ModularAvatarMenuItem;
                    if (targetComp != null && removedComponents.Add(targetComp))
                    {
                        RemoveOrDisableComponent(targetComp, options.DestroyMaMenuItemComponent);
                        report.MaComponentsAffected++;
                        report.ControlsRemoved++;
                    }
                }
                else if (node.SourceKind == MenuNodeSourceKind.MaMenuInstaller && node.MaInstaller != null)
                {
                    var targetComp = remapCompObj(node.MaInstaller) as ModularAvatarMenuInstaller;
                    if (targetComp != null && removedComponents.Add(targetComp))
                    {
                        RemoveOrDisableComponent(targetComp, options.DestroyMaMenuItemComponent);
                        report.MaComponentsAffected++;
                    }
                }
                else if (node.SourceKind == MenuNodeSourceKind.MaMenuGroup && node.MaMenuGroup != null)
                {
                    var targetComp = remapCompObj(node.MaMenuGroup) as ModularAvatarMenuGroup;
                    if (targetComp != null && removedComponents.Add(targetComp))
                    {
                        RemoveOrDisableComponent(targetComp, options.DestroyMaMenuItemComponent);
                        report.MaComponentsAffected++;
                    }
                }
            }

            // For surviving MA MenuInstallers & MenuItems referencing a cloned VRCExpressionsMenu, remap pointers!
            if (options.ApplyMode == ApplyMode.CloneAssetsSafe && vrcMenuMap.Count > 0)
            {
                foreach (var node in analysis.MenuNodesById.Values)
                {
                    if (plan.AllRemovedMenuIds.Contains(node.Id)) continue;

                    if (node.MaInstaller != null)
                    {
                        var inst = remapCompObj(node.MaInstaller) as ModularAvatarMenuInstaller;
                        if (inst != null && !removedComponents.Contains(inst))
                        {
                            bool changed = false;
                            if (inst.menuToAppend != null && vrcMenuMap.TryGetValue(inst.menuToAppend, out var mappedAppend))
                            {
                                Undo.RecordObject(inst, "AvCleaner: Remap MA MenuInstaller");
                                inst.menuToAppend = mappedAppend;
                                changed = true;
                            }
                            if (inst.installTargetMenu != null && vrcMenuMap.TryGetValue(inst.installTargetMenu, out var mappedTarget))
                            {
                                if (!changed) Undo.RecordObject(inst, "AvCleaner: Remap MA MenuInstaller");
                                inst.installTargetMenu = mappedTarget;
                                changed = true;
                            }
                            if (changed)
                            {
                                EditorUtility.SetDirty(inst);
                                report.MaComponentsAffected++;
                            }
                        }
                    }

                    if (node.MaMenuItem != null && node.MaMenuItem.Control != null && node.MaMenuItem.Control.subMenu != null)
                    {
                        var item = remapCompObj(node.MaMenuItem) as ModularAvatarMenuItem;
                        if (item != null && !removedComponents.Contains(item) &&
                            vrcMenuMap.TryGetValue(item.Control.subMenu, out var mappedSub))
                        {
                            Undo.RecordObject(item, "AvCleaner: Remap MA MenuItem SubMenu");
                            item.Control.subMenu = mappedSub;
                            EditorUtility.SetDirty(item);
                            report.MaComponentsAffected++;
                        }
                    }
                }
            }
#endif
        }

        // =========================================================================
        // STEP 3: VRCExpressionParameters
        // =========================================================================
        private static void ProcessVrcExpressionParameters(
            AvatarAnalysisResult analysis,
            DeletionPlan plan,
            bool cloneMode,
            string outputFolder,
            VRCAvatarDescriptor targetDescriptor,
            AvCleanerApplyReport report)
        {
            var origParams = analysis.ExpressionParametersAsset;
            if (origParams == null || origParams.parameters == null) return;

            var namesToRemove = new HashSet<string>(
                plan.ParametersToRemove
                    .Where(e => e.Parameter.InVrcExpressionParams)
                    .Select(e => e.Parameter.Name),
                StringComparer.Ordinal);

            if (namesToRemove.Count == 0) return;

            VRCExpressionParameters workParams = origParams;
            if (cloneMode)
            {
                workParams = CopyAssetIntoFolder(origParams, outputFolder, report);
                if (workParams == null) return;

                Undo.RecordObject(targetDescriptor, "AvCleaner: Assign Cloned ExpressionParameters");
                targetDescriptor.expressionParameters = workParams;
                EditorUtility.SetDirty(targetDescriptor);
            }

            Undo.RecordObject(workParams, "AvCleaner: Remove ExpressionParameters");
            var beforeCount = workParams.parameters.Length;
            workParams.parameters = workParams.parameters
                .Where(p => p != null && !namesToRemove.Contains(p.name))
                .ToArray();
            report.ExpressionParamsRemoved = beforeCount - workParams.parameters.Length;
            EditorUtility.SetDirty(workParams);
        }

        // =========================================================================
        // STEP 4: Modular Avatar Parameters
        // =========================================================================
        private static void ProcessMaParameters(
            AvatarAnalysisResult analysis,
            DeletionPlan plan,
            Func<Component, Component> remapCompObj,
            AvCleanerApplyReport report)
        {
#if AVCLEANER_MODULAR_AVATAR
            var indicesByComp = new Dictionary<ModularAvatarParameters, HashSet<int>>();
            foreach (var entry in plan.ParametersToRemove)
            {
                foreach (var maRef in entry.Parameter.MaEntries)
                {
                    if (maRef.Component == null) continue;
                    var targetComp = remapCompObj(maRef.Component) as ModularAvatarParameters;
                    if (targetComp == null) continue;
                    if (!indicesByComp.TryGetValue(targetComp, out var idxSet))
                    {
                        idxSet = new HashSet<int>();
                        indicesByComp[targetComp] = idxSet;
                    }
                    idxSet.Add(maRef.EntryIndex);
                }
            }

            foreach (var kvp in indicesByComp)
            {
                var comp = kvp.Key;
                Undo.RecordObject(comp, "AvCleaner: Remove MA Parameters");
                foreach (int idx in kvp.Value.OrderByDescending(i => i))
                {
                    if (idx >= 0 && idx < comp.parameters.Count)
                    {
                        comp.parameters.RemoveAt(idx);
                        report.MaParamsRemoved++;
                    }
                }
                EditorUtility.SetDirty(comp);
                report.MaComponentsAffected++;
            }
#endif
        }

        // =========================================================================
        // STEP 5: AnimatorControllers (DBT Branches, Layers, LayerControl Remap, Params)
        // =========================================================================
        private static void ProcessAnimatorControllers(
            AvatarAnalysisResult analysis,
            DeletionPlan plan,
            AvCleanerOptions options,
            bool cloneMode,
            string outputFolder,
            VRCAvatarDescriptor targetDescriptor,
            Func<Component, Component> remapCompObj,
            AvCleanerApplyReport report)
        {
            // Group planned work per AnimatorController asset
            var layersToDeleteByCtrl = new Dictionary<AnimatorController, HashSet<int>>();
            var dbtBranchesByCtrl = new Dictionary<AnimatorController, List<DirectBlendTreeBranchInfo>>();
            var rawParamsToDeleteByCtrl = new Dictionary<AnimatorController, HashSet<string>>();
            var affectedOrigControllers = new HashSet<AnimatorController>();

            foreach (var lr in plan.LayersToRemove)
            {
                var ac = lr.Layer.ControllerInfo?.Controller;
                if (ac == null) continue;
                affectedOrigControllers.Add(ac);
                if (!layersToDeleteByCtrl.TryGetValue(ac, out var set))
                {
                    set = new HashSet<int>();
                    layersToDeleteByCtrl[ac] = set;
                }
                set.Add(lr.Layer.LayerIndex);
            }

            foreach (var brEntry in plan.DbtBranchesToRemove)
            {
                var ac = brEntry.Branch.OwnerLayer?.ControllerInfo?.Controller;
                if (ac == null) continue;
                affectedOrigControllers.Add(ac);
                if (!dbtBranchesByCtrl.TryGetValue(ac, out var list))
                {
                    list = new List<DirectBlendTreeBranchInfo>();
                    dbtBranchesByCtrl[ac] = list;
                }
                list.Add(brEntry.Branch);
            }

            foreach (var pe in plan.ParametersToRemove)
            {
                foreach (var def in pe.Parameter.AnimatorDefinitions)
                {
                    var ac = def.ControllerInfo?.Controller;
                    if (ac == null) continue;
                    affectedOrigControllers.Add(ac);
                    if (!rawParamsToDeleteByCtrl.TryGetValue(ac, out var set))
                    {
                        set = new HashSet<string>(StringComparer.Ordinal);
                        rawParamsToDeleteByCtrl[ac] = set;
                    }
                    set.Add(def.ParameterName);
                }
            }

            if (affectedOrigControllers.Count == 0) return;

            // Clone modified AnimatorControllers if in Clone mode
            var ctrlMap = new Dictionary<AnimatorController, AnimatorController>();
            if (cloneMode)
            {
                string animSubFolder = EnsureSubFolder(outputFolder, "Animators");
                foreach (var origAc in affectedOrigControllers)
                {
                    var cloned = CopyAssetIntoFolder(origAc, animSubFolder, report);
                    if (cloned != null)
                    {
                        ctrlMap[origAc] = cloned;
                    }
                }

                // Re-point Descriptor layers & MA MergeAnimators to cloned controllers
                Undo.RecordObject(targetDescriptor, "AvCleaner: Assign Cloned Animators");
                bool descriptorDirty = false;

                if (targetDescriptor.baseAnimationLayers != null)
                {
                    for (int i = 0; i < targetDescriptor.baseAnimationLayers.Length; i++)
                    {
                        var l = targetDescriptor.baseAnimationLayers[i];
                        if (l.animatorController is AnimatorController ac && ctrlMap.TryGetValue(ac, out var mapped))
                        {
                            l.animatorController = mapped;
                            targetDescriptor.baseAnimationLayers[i] = l;
                            descriptorDirty = true;
                        }
                    }
                }
                if (targetDescriptor.specialAnimationLayers != null)
                {
                    for (int i = 0; i < targetDescriptor.specialAnimationLayers.Length; i++)
                    {
                        var l = targetDescriptor.specialAnimationLayers[i];
                        if (l.animatorController is AnimatorController ac && ctrlMap.TryGetValue(ac, out var mapped))
                        {
                            l.animatorController = mapped;
                            targetDescriptor.specialAnimationLayers[i] = l;
                            descriptorDirty = true;
                        }
                    }
                }
                if (descriptorDirty) EditorUtility.SetDirty(targetDescriptor);

#if AVCLEANER_MODULAR_AVATAR
                foreach (var ctrlInfo in analysis.Controllers)
                {
                    if (!ctrlInfo.IsModularAvatar || ctrlInfo.MaMergeAnimator == null) continue;
                    if (ctrlInfo.Controller == null || !ctrlMap.TryGetValue(ctrlInfo.Controller, out var mapped)) continue;

                    var targetMa = remapCompObj(ctrlInfo.MaMergeAnimator) as ModularAvatarMergeAnimator;
                    if (targetMa != null)
                    {
                        Undo.RecordObject(targetMa, "AvCleaner: Assign Cloned MA Animator");
                        targetMa.animator = mapped;
                        EditorUtility.SetDirty(targetMa);
                        report.MaComponentsAffected++;
                    }
                }
#endif
            }
            else
            {
                foreach (var origAc in affectedOrigControllers)
                {
                    ctrlMap[origAc] = origAc;
                }
            }

            // Track oldIndex -> newIndex per BlendableLayer for VRCAnimatorLayerControl remapping
            var indexMapsByPlayable = new Dictionary<VRC_AnimatorLayerControl.BlendableLayer, Dictionary<int, int>>();

            foreach (var origAc in affectedOrigControllers)
            {
                if (!ctrlMap.TryGetValue(origAc, out var workAc) || workAc == null) continue;

                Undo.RecordObject(workAc, "AvCleaner: Modify AnimatorController");

                // 5a. Remove Direct BlendTree branches (before layer indices shift!)
                if (dbtBranchesByCtrl.TryGetValue(origAc, out var branches))
                {
                    int removedBranches = RemoveDirectBlendTreeBranchesInController(workAc, branches);
                    report.DbtBranchesRemoved += removedBranches;
                }

                // 5b. Remove Layers (and build index remap table)
                if (layersToDeleteByCtrl.TryGetValue(origAc, out var layerIdxSet) && layerIdxSet.Count > 0)
                {
                    int originalLayerCount = workAc.layers.Length;
                    var originalWeights = workAc.layers.Select(l => l.defaultWeight).ToArray();

                    // Remove in descending order
                    foreach (int idx in layerIdxSet.OrderByDescending(i => i))
                    {
                        if (idx >= 0 && idx < workAc.layers.Length)
                        {
                            workAc.RemoveLayer(idx);
                            report.LayersRemoved++;
                        }
                    }

                    // Layer 0 weight safety: if Layer 0 was deleted and the new Layer 0 originally had defaultWeight < 0.999
                    bool insertedDummyBase = false;
                    if (layerIdxSet.Contains(0) && workAc.layers.Length > 0)
                    {
                        int firstSurvivingOrigIdx = -1;
                        for (int i = 0; i < originalLayerCount; i++)
                        {
                            if (!layerIdxSet.Contains(i))
                            {
                                firstSurvivingOrigIdx = i;
                                break;
                            }
                        }

                        if (firstSurvivingOrigIdx > 0 && originalWeights[firstSurvivingOrigIdx] < 0.999f)
                        {
                            InsertEmptyBaseLayerAtZero(workAc);
                            insertedDummyBase = true;
                            report.Logs.Add($"{workAc.name}: Layer 0削除後のWeight維持のため空のBase Layerを先頭に挿入しました。");
                        }
                    }

                    // Build oldIndex -> newIndex map
                    var oldToNew = new Dictionary<int, int>();
                    int newIdx = insertedDummyBase ? 1 : 0;
                    for (int oldIdx = 0; oldIdx < originalLayerCount; oldIdx++)
                    {
                        if (!layerIdxSet.Contains(oldIdx))
                        {
                            oldToNew[oldIdx] = newIdx++;
                        }
                    }

                    // Register map if this is a base Descriptor controller (FX, Gesture, Action, Additive)
                    foreach (var ctrlInfo in analysis.Controllers)
                    {
                        if (!ctrlInfo.IsModularAvatar && !ctrlInfo.IsSpecialLayer && ctrlInfo.Controller == origAc)
                        {
                            if (TryMapAnimLayerTypeToBlendable(ctrlInfo.LayerType, out var playable))
                            {
                                indexMapsByPlayable[playable] = oldToNew;
                            }
                        }
                    }

                    // If an MA MergeAnimator now has 0 layers left, disable/remove component if option enabled
#if AVCLEANER_MODULAR_AVATAR
                    if (workAc.layers.Length == 0 && options.RemoveEmptyMaMergeAnimator)
                    {
                        foreach (var ctrlInfo in analysis.Controllers)
                        {
                            if (ctrlInfo.IsModularAvatar && ctrlInfo.Controller == origAc && ctrlInfo.MaMergeAnimator != null)
                            {
                                var targetMa = remapCompObj(ctrlInfo.MaMergeAnimator) as ModularAvatarMergeAnimator;
                                if (targetMa != null)
                                {
                                    RemoveOrDisableComponent(targetMa, options.DestroyMaMenuItemComponent);
                                    report.MaComponentsAffected++;
                                    report.Logs.Add($"全レイヤー削除により MA MergeAnimator をクリーンアップ: {targetMa.gameObject.name}");
                                }
                            }
                        }
                    }
#endif
                }

                // 5c. Remove Animator Parameters (DOUBLE-CHECKED: never remove a param still referenced by any surviving layer!)
                if (rawParamsToDeleteByCtrl.TryGetValue(origAc, out var candidateRawParams) && candidateRawParams.Count > 0)
                {
                    var stillUsed = CollectAllReferencedParamsInController(workAc);
                    var currentParams = workAc.parameters;
                    for (int pi = currentParams.Length - 1; pi >= 0; pi--)
                    {
                        string pName = currentParams[pi].name;
                        if (candidateRawParams.Contains(pName) && !stillUsed.Contains(pName))
                        {
                            workAc.RemoveParameter(pi);
                            report.AnimatorParamsRemoved++;
                        }
                    }
                }

                EditorUtility.SetDirty(workAc);
                report.ControllersModified++;
            }

            // 5d. Remap VRCAnimatorLayerControl indices across Descriptor controllers
            if (options.RemapLayerControlIndices && indexMapsByPlayable.Count > 0)
            {
                var descriptorControllers = new HashSet<AnimatorController>();
                if (targetDescriptor.baseAnimationLayers != null)
                {
                    foreach (var l in targetDescriptor.baseAnimationLayers)
                    {
                        if (!l.isDefault && l.animatorController is AnimatorController ac) descriptorControllers.Add(ac);
                    }
                }
                if (targetDescriptor.specialAnimationLayers != null)
                {
                    foreach (var l in targetDescriptor.specialAnimationLayers)
                    {
                        if (!l.isDefault && l.animatorController is AnimatorController ac) descriptorControllers.Add(ac);
                    }
                }

                foreach (var ac in descriptorControllers)
                {
                    // Note: if this controller wasn't already cloned in cloneMode and needs a LayerControl remap, clone it now!
                    AnimatorController workAc = ac;
                    if (cloneMode && !ctrlMap.Values.Contains(ac) && ControllerNeedsLayerControlRemap(ac, indexMapsByPlayable))
                    {
                        string animSubFolder = EnsureSubFolder(outputFolder, "Animators");
                        workAc = CopyAssetIntoFolder(ac, animSubFolder, report);
                        if (workAc != null)
                        {
                            ReplaceDescriptorControllerReference(targetDescriptor, ac, workAc);
                            report.ControllersModified++;
                        }
                    }

                    if (workAc != null)
                    {
                        int remapped = RemapLayerControlsInController(workAc, indexMapsByPlayable);
                        if (remapped > 0)
                        {
                            EditorUtility.SetDirty(workAc);
                            report.LayerControlsRemapped += remapped;
                        }
                    }
                }
            }
        }

        private static int RemoveDirectBlendTreeBranchesInController(AnimatorController workAc, List<DirectBlendTreeBranchInfo> branches)
        {
            int removedCount = 0;
            var byLayer = branches.GroupBy(b => b.OwnerLayer.LayerIndex);

            foreach (var layerGroup in byLayer)
            {
                int layerIdx = layerGroup.Key;
                if (layerIdx < 0 || layerIdx >= workAc.layers.Length) continue;
                var sm = workAc.layers[layerIdx].stateMachine;
                if (sm == null) continue;

                // Collect all Direct BlendTrees in this layer
                var directBts = new List<BlendTree>();
                CollectDirectBlendTrees(sm, new HashSet<AnimatorStateMachine>(), new HashSet<BlendTree>(), directBts);

                // Match each planned branch to its corresponding BlendTree in workAc
                var indicesToRemoveByBt = new Dictionary<BlendTree, HashSet<int>>();
                foreach (var br in layerGroup)
                {
                    string targetBtName = br.ParentBlendTree != null ? br.ParentBlendTree.name : null;
                    foreach (var bt in directBts)
                    {
                        if (targetBtName != null && bt.name != targetBtName) continue;
                        var children = bt.children;
                        if (br.ChildIndex >= 0 && br.ChildIndex < children.Length)
                        {
                            var child = children[br.ChildIndex];
                            bool paramMatches = string.IsNullOrEmpty(br.DirectBlendParameter) ||
                                                string.Equals(child.directBlendParameter, br.DirectBlendParameter, StringComparison.Ordinal);
                            bool nameMatches = child.motion == null
                                ? br.ChildMotion == null
                                : (br.ChildMotion != null && child.motion.name == br.ChildMotion.name);

                            if (paramMatches && nameMatches)
                            {
                                if (!indicesToRemoveByBt.TryGetValue(bt, out var idxSet))
                                {
                                    idxSet = new HashSet<int>();
                                    indicesToRemoveByBt[bt] = idxSet;
                                }
                                idxSet.Add(br.ChildIndex);
                                break;
                            }
                        }
                    }
                }

                foreach (var kvp in indicesToRemoveByBt)
                {
                    var bt = kvp.Key;
                    Undo.RecordObject(bt, "AvCleaner: Remove Direct BlendTree Branch");
                    foreach (int ci in kvp.Value.OrderByDescending(i => i))
                    {
                        if (ci >= 0 && ci < bt.children.Length)
                        {
                            bt.RemoveChild(ci);
                            removedCount++;
                        }
                    }
                    EditorUtility.SetDirty(bt);
                }
            }

            return removedCount;
        }

        private static void CollectDirectBlendTrees(
            AnimatorStateMachine sm,
            HashSet<AnimatorStateMachine> visitedSm,
            HashSet<BlendTree> visitedBt,
            List<BlendTree> outList)
        {
            if (sm == null || !visitedSm.Add(sm)) return;

            foreach (var cs in sm.states)
            {
                if (cs.state != null && cs.state.motion is BlendTree bt)
                {
                    CollectDirectBlendTreesRecursive(bt, visitedBt, outList);
                }
            }

            foreach (var csm in sm.stateMachines)
            {
                CollectDirectBlendTrees(csm.stateMachine, visitedSm, visitedBt, outList);
            }
        }

        private static void CollectDirectBlendTreesRecursive(BlendTree bt, HashSet<BlendTree> visitedBt, List<BlendTree> outList)
        {
            if (bt == null || !visitedBt.Add(bt)) return;
            if (bt.blendType == BlendTreeType.Direct)
            {
                outList.Add(bt);
            }
            foreach (var c in bt.children)
            {
                if (c.motion is BlendTree childBt)
                {
                    CollectDirectBlendTreesRecursive(childBt, visitedBt, outList);
                }
            }
        }

        private static void InsertEmptyBaseLayerAtZero(AnimatorController ac)
        {
            var newSm = new AnimatorStateMachine
            {
                name = "AvCleaner_Base",
                hideFlags = HideFlags.HideInHierarchy
            };
            AssetDatabase.AddObjectToAsset(newSm, ac);

            var baseLayer = new AnimatorControllerLayer
            {
                name = "AvCleaner_Base",
                defaultWeight = 1f,
                stateMachine = newSm
            };

            var existing = ac.layers;
            var newLayers = new AnimatorControllerLayer[existing.Length + 1];
            newLayers[0] = baseLayer;
            Array.Copy(existing, 0, newLayers, 1, existing.Length);
            ac.layers = newLayers;
        }

        // =========================================================================
        // STEP 6: Modular Avatar MergeBlendTree
        // =========================================================================
        private static void ProcessMaMergeBlendTrees(
            AvatarAnalysisResult analysis,
            DeletionPlan plan,
            bool cloneMode,
            string outputFolder,
            Func<Component, Component> remapCompObj,
            AvCleanerApplyReport report)
        {
#if AVCLEANER_MODULAR_AVATAR
            var mbtBranches = plan.DbtBranchesToRemove
                .Where(b => b.Branch.OwnerMergeBlendTree != null && b.Branch.OwnerMergeBlendTree.Component != null)
                .GroupBy(b => b.Branch.OwnerMergeBlendTree)
                .ToList();

            if (mbtBranches.Count == 0) return;

            string btSubFolder = cloneMode ? EnsureSubFolder(outputFolder, "BlendTrees") : null;

            foreach (var grp in mbtBranches)
            {
                var mbtRef = grp.Key;
                var targetComp = remapCompObj(mbtRef.Component) as ModularAvatarMergeBlendTree;
                if (targetComp == null || !(targetComp.Motion is BlendTree origRootBt)) continue;

                BlendTree workRootBt = origRootBt;
                if (cloneMode)
                {
                    workRootBt = CopyAssetIntoFolder(origRootBt, btSubFolder, report);
                    if (workRootBt == null) continue;
                    Undo.RecordObject(targetComp, "AvCleaner: Assign Cloned BlendTree");
                    targetComp.Motion = workRootBt;
                    EditorUtility.SetDirty(targetComp);
                    report.MaComponentsAffected++;
                }

                var directBts = new List<BlendTree>();
                CollectDirectBlendTreesRecursive(workRootBt, new HashSet<BlendTree>(), directBts);

                var indicesToRemoveByBt = new Dictionary<BlendTree, HashSet<int>>();
                foreach (var entry in grp)
                {
                    var br = entry.Branch;
                    foreach (var bt in directBts)
                    {
                        if (br.ParentBlendTree != null && bt.name != br.ParentBlendTree.name) continue;
                        if (br.ChildIndex >= 0 && br.ChildIndex < bt.children.Length)
                        {
                            var child = bt.children[br.ChildIndex];
                            if (string.IsNullOrEmpty(br.DirectBlendParameter) ||
                                string.Equals(child.directBlendParameter, br.DirectBlendParameter, StringComparison.Ordinal))
                            {
                                if (!indicesToRemoveByBt.TryGetValue(bt, out var set))
                                {
                                    set = new HashSet<int>();
                                    indicesToRemoveByBt[bt] = set;
                                }
                                set.Add(br.ChildIndex);
                                break;
                            }
                        }
                    }
                }

                foreach (var kvp in indicesToRemoveByBt)
                {
                    Undo.RecordObject(kvp.Key, "AvCleaner: Remove MergeBlendTree Branch");
                    foreach (int ci in kvp.Value.OrderByDescending(i => i))
                    {
                        if (ci >= 0 && ci < kvp.Key.children.Length)
                        {
                            kvp.Key.RemoveChild(ci);
                            report.DbtBranchesRemoved++;
                        }
                    }
                    EditorUtility.SetDirty(kvp.Key);
                }
            }
#endif
        }

        // =========================================================================
        // Helpers: Parameter Scan, LayerControl Remap, Asset Copy, Hierarchy Remap
        // =========================================================================
        private static HashSet<string> CollectAllReferencedParamsInController(AnimatorController ac)
        {
            var used = new HashSet<string>(StringComparer.Ordinal);
            if (ac == null) return used;

            var visitedSm = new HashSet<AnimatorStateMachine>();
            var visitedBt = new HashSet<BlendTree>();

            foreach (var layer in ac.layers)
            {
                CollectParamsInStateMachine(layer.stateMachine, visitedSm, visitedBt, used);
            }
            return used;
        }

        private static void CollectParamsInStateMachine(
            AnimatorStateMachine sm,
            HashSet<AnimatorStateMachine> visitedSm,
            HashSet<BlendTree> visitedBt,
            HashSet<string> used)
        {
            if (sm == null || !visitedSm.Add(sm)) return;

            CollectParamsInTransitions(sm.anyStateTransitions, used);
            CollectParamsInTransitions(sm.entryTransitions, used);
            CollectParamsInBehaviours(sm.behaviours, used);

            foreach (var cs in sm.states)
            {
                var st = cs.state;
                if (st == null) continue;
                CollectParamsInTransitions(st.transitions, used);
                CollectParamsInBehaviours(st.behaviours, used);

                if (st.speedParameterActive && !string.IsNullOrEmpty(st.speedParameter)) used.Add(st.speedParameter);
                if (st.mirrorParameterActive && !string.IsNullOrEmpty(st.mirrorParameter)) used.Add(st.mirrorParameter);
                if (st.cycleOffsetParameterActive && !string.IsNullOrEmpty(st.cycleOffsetParameter)) used.Add(st.cycleOffsetParameter);
                if (st.timeParameterActive && !string.IsNullOrEmpty(st.timeParameter)) used.Add(st.timeParameter);

                if (st.motion is BlendTree bt)
                {
                    CollectParamsInBlendTree(bt, visitedBt, used);
                }
            }

            foreach (var csm in sm.stateMachines)
            {
                if (csm.stateMachine == null) continue;
                CollectParamsInTransitions(sm.GetStateMachineTransitions(csm.stateMachine), used);
                CollectParamsInStateMachine(csm.stateMachine, visitedSm, visitedBt, used);
            }
        }

        private static void CollectParamsInTransitions(AnimatorTransitionBase[] transitions, HashSet<string> used)
        {
            if (transitions == null) return;
            foreach (var tr in transitions)
            {
                if (tr == null || tr.conditions == null) continue;
                foreach (var c in tr.conditions)
                {
                    if (!string.IsNullOrEmpty(c.parameter)) used.Add(c.parameter);
                }
            }
        }

        private static void CollectParamsInBehaviours(StateMachineBehaviour[] behaviours, HashSet<string> used)
        {
            if (behaviours == null) return;
            foreach (var b in behaviours)
            {
                if (b is VRCAvatarParameterDriver driver && driver.parameters != null)
                {
                    foreach (var p in driver.parameters)
                    {
                        if (!string.IsNullOrEmpty(p.name)) used.Add(p.name);
                        if (p.type == VRC_AvatarParameterDriver.ChangeType.Copy && !string.IsNullOrEmpty(p.source))
                        {
                            used.Add(p.source);
                        }
                    }
                }
            }
        }

        private static void CollectParamsInBlendTree(BlendTree bt, HashSet<BlendTree> visitedBt, HashSet<string> used)
        {
            if (bt == null || !visitedBt.Add(bt)) return;

            if (bt.blendType == BlendTreeType.Direct)
            {
                foreach (var c in bt.children)
                {
                    if (!string.IsNullOrEmpty(c.directBlendParameter)) used.Add(c.directBlendParameter);
                    if (c.motion is BlendTree childBt) CollectParamsInBlendTree(childBt, visitedBt, used);
                }
            }
            else
            {
                if (!string.IsNullOrEmpty(bt.blendParameter)) used.Add(bt.blendParameter);
                if (bt.blendType != BlendTreeType.Simple1D && !string.IsNullOrEmpty(bt.blendParameterY)) used.Add(bt.blendParameterY);
                foreach (var c in bt.children)
                {
                    if (c.motion is BlendTree childBt) CollectParamsInBlendTree(childBt, visitedBt, used);
                }
            }
        }

        private static bool TryMapAnimLayerTypeToBlendable(
            VRCAvatarDescriptor.AnimLayerType layerType,
            out VRC_AnimatorLayerControl.BlendableLayer playable)
        {
            switch (layerType)
            {
                case VRCAvatarDescriptor.AnimLayerType.Action:
                    playable = VRC_AnimatorLayerControl.BlendableLayer.Action;
                    return true;
                case VRCAvatarDescriptor.AnimLayerType.Additive:
                    playable = VRC_AnimatorLayerControl.BlendableLayer.Additive;
                    return true;
                case VRCAvatarDescriptor.AnimLayerType.FX:
                    playable = VRC_AnimatorLayerControl.BlendableLayer.FX;
                    return true;
                case VRCAvatarDescriptor.AnimLayerType.Gesture:
                    playable = VRC_AnimatorLayerControl.BlendableLayer.Gesture;
                    return true;
                default:
                    playable = VRC_AnimatorLayerControl.BlendableLayer.FX;
                    return false;
            }
        }

        private static bool ControllerNeedsLayerControlRemap(
            AnimatorController ac,
            Dictionary<VRC_AnimatorLayerControl.BlendableLayer, Dictionary<int, int>> indexMaps)
        {
            foreach (var lc in EnumerateLayerControls(ac))
            {
                if (indexMaps.TryGetValue(lc.playable, out var map))
                {
                    if (!map.TryGetValue(lc.layer, out int newIdx) || newIdx != lc.layer)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static int RemapLayerControlsInController(
            AnimatorController ac,
            Dictionary<VRC_AnimatorLayerControl.BlendableLayer, Dictionary<int, int>> indexMaps)
        {
            int count = 0;
            foreach (var lc in EnumerateLayerControls(ac))
            {
                if (indexMaps.TryGetValue(lc.playable, out var map))
                {
                    if (map.TryGetValue(lc.layer, out int newIdx))
                    {
                        if (newIdx != lc.layer)
                        {
                            Undo.RecordObject(lc, "AvCleaner: Remap VRCAnimatorLayerControl");
                            lc.layer = newIdx;
                            EditorUtility.SetDirty(lc);
                            count++;
                        }
                    }
                }
            }
            return count;
        }

        private static IEnumerable<VRCAnimatorLayerControl> EnumerateLayerControls(AnimatorController ac)
        {
            if (ac == null) yield break;
            var visited = new HashSet<AnimatorStateMachine>();
            var stack = new Stack<AnimatorStateMachine>();

            foreach (var l in ac.layers)
            {
                if (l.stateMachine != null) stack.Push(l.stateMachine);
            }

            while (stack.Count > 0)
            {
                var sm = stack.Pop();
                if (!visited.Add(sm)) continue;

                if (sm.behaviours != null)
                {
                    foreach (var b in sm.behaviours)
                    {
                        if (b is VRCAnimatorLayerControl lc) yield return lc;
                    }
                }

                if (sm.states != null)
                {
                    foreach (var cs in sm.states)
                    {
                        if (cs.state == null || cs.state.behaviours == null) continue;
                        foreach (var b in cs.state.behaviours)
                        {
                            if (b is VRCAnimatorLayerControl lc) yield return lc;
                        }
                    }
                }

                if (sm.stateMachines != null)
                {
                    foreach (var csm in sm.stateMachines)
                    {
                        if (csm.stateMachine != null) stack.Push(csm.stateMachine);
                    }
                }
            }
        }

        private static void ReplaceDescriptorControllerReference(
            VRCAvatarDescriptor descriptor,
            AnimatorController oldAc,
            AnimatorController newAc)
        {
            Undo.RecordObject(descriptor, "AvCleaner: Replace Descriptor Controller");
            if (descriptor.baseAnimationLayers != null)
            {
                for (int i = 0; i < descriptor.baseAnimationLayers.Length; i++)
                {
                    if (descriptor.baseAnimationLayers[i].animatorController == oldAc)
                    {
                        var l = descriptor.baseAnimationLayers[i];
                        l.animatorController = newAc;
                        descriptor.baseAnimationLayers[i] = l;
                    }
                }
            }
            if (descriptor.specialAnimationLayers != null)
            {
                for (int i = 0; i < descriptor.specialAnimationLayers.Length; i++)
                {
                    if (descriptor.specialAnimationLayers[i].animatorController == oldAc)
                    {
                        var l = descriptor.specialAnimationLayers[i];
                        l.animatorController = newAc;
                        descriptor.specialAnimationLayers[i] = l;
                    }
                }
            }
            EditorUtility.SetDirty(descriptor);
        }

        private static void RemoveOrDisableComponent(Behaviour comp, bool destroy)
        {
            if (comp == null) return;
            if (destroy)
            {
                Undo.DestroyObjectImmediate(comp);
            }
            else
            {
                Undo.RecordObject(comp, "AvCleaner: Disable Component");
                comp.enabled = false;
                EditorUtility.SetDirty(comp);
            }
        }

        private static T FindMatchingComponent<T>(Transform origRoot, Transform clonedRoot, T origComp) where T : Component
        {
            if (origComp == null) return null;
            string relPath = AnimationUtility.CalculateTransformPath(origComp.transform, origRoot);
            Transform targetTransform = string.IsNullOrEmpty(relPath) ? clonedRoot : clonedRoot.Find(relPath);
            if (targetTransform == null) return null;

            var origComps = origComp.gameObject.GetComponents(origComp.GetType());
            int index = Array.IndexOf(origComps, origComp);
            var targetComps = targetTransform.gameObject.GetComponents(origComp.GetType());
            if (index >= 0 && index < targetComps.Length)
            {
                return targetComps[index] as T;
            }
            return targetTransform.GetComponent(origComp.GetType()) as T;
        }

        private static string SanitizeFolderName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "Avatar";
            var invalid = Path.GetInvalidFileNameChars();
            var chars = name.Select(c => (invalid.Contains(c) || c == '\'' || c == '/' || c == '\\') ? '_' : c).ToArray();
            return new string(chars).Trim();
        }

        private static string CreateUniqueOutputFolder(string baseFolder, string avatarName)
        {
            if (string.IsNullOrWhiteSpace(baseFolder) || !baseFolder.StartsWith("Assets", StringComparison.Ordinal))
            {
                baseFolder = "Assets/AvCleaner_Output";
            }
            baseFolder = baseFolder.Replace('\\', '/').TrimEnd('/');
            EnsureFolderHierarchy(baseFolder);

            string safeName = SanitizeFolderName(avatarName);
            string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string folderName = $"{safeName}_Cleaned_{timestamp}";
            string fullPath = $"{baseFolder}/{folderName}";
            fullPath = AssetDatabase.GenerateUniqueAssetPath(fullPath);

            string parent = Path.GetDirectoryName(fullPath).Replace('\\', '/');
            string leaf = Path.GetFileName(fullPath);
            AssetDatabase.CreateFolder(parent, leaf);
            return fullPath;
        }

        private static void EnsureFolderHierarchy(string assetFolderPath)
        {
            string[] parts = assetFolderPath.Split('/');
            string current = parts[0]; // "Assets"
            for (int i = 1; i < parts.Length; i++)
            {
                if (string.IsNullOrEmpty(parts[i])) continue;
                string next = $"{current}/{parts[i]}";
                if (!AssetDatabase.IsValidFolder(next))
                {
                    AssetDatabase.CreateFolder(current, parts[i]);
                }
                current = next;
            }
        }

        private static string EnsureSubFolder(string parentFolder, string subName)
        {
            string path = $"{parentFolder}/{subName}";
            if (!AssetDatabase.IsValidFolder(path))
            {
                AssetDatabase.CreateFolder(parentFolder, subName);
            }
            return path;
        }

        private static T CopyAssetIntoFolder<T>(T sourceAsset, string targetFolder, AvCleanerApplyReport report) where T : UnityEngine.Object
        {
            if (sourceAsset == null) return null;
            string srcPath = AssetDatabase.GetAssetPath(sourceAsset);
            if (string.IsNullOrEmpty(srcPath))
            {
                report.Warnings.Add($"アセットパスが取得できないため複製できませんでした: {sourceAsset.name}");
                return null;
            }

            string fileName = Path.GetFileName(srcPath);
            string dstPath = AssetDatabase.GenerateUniqueAssetPath($"{targetFolder}/{fileName}");
            if (!AssetDatabase.CopyAsset(srcPath, dstPath))
            {
                report.Warnings.Add($"アセット複製に失敗しました: {srcPath} -> {dstPath}");
                return null;
            }

            report.CreatedAssetPaths.Add(dstPath);
            return AssetDatabase.LoadAssetAtPath<T>(dstPath);
        }
    }
}
