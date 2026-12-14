using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Avatars.ScriptableObjects;
using VRC.SDK3.Dynamics.Contact.Components;
using VRC.SDK3.Dynamics.PhysBone.Components;
using VRC.SDKBase;
#if AVCLEANER_MODULAR_AVATAR
using nadena.dev.modular_avatar.core;
#endif

namespace AvCleaner.Editor
{
    public static class AvCleanerAnalyzer
    {
        public static readonly HashSet<string> VrcBuiltInParameters = new HashSet<string>(StringComparer.Ordinal)
        {
            "IsLocal",
            "PreviewMode",
            "Viseme",
            "Voice",
            "GestureLeft",
            "GestureRight",
            "GestureLeftWeight",
            "GestureRightWeight",
            "AngularY",
            "VelocityX",
            "VelocityY",
            "VelocityZ",
            "VelocityMagnitude",
            "Upright",
            "Grounded",
            "Seated",
            "AFK",
            "TrackingType",
            "VRMode",
            "MuteSelf",
            "InStation",
            "Earmuffs",
            "IsOnFriendsList",
            "AvatarVersion",
            "ScaleModified",
            "ScaleFactor",
            "ScaleFactorInverse",
            "EyeHeightAsMeters",
            "EyeHeightAsPercent",
            "IsAnimatorEnabled",
            // Legacy VRC parameters
            "VRCEmote",
            "VRCFaceBlendH",
            "VRCFaceBlendV"
        };

        private static readonly string[] PhysBoneSuffixes =
        {
            "_IsGrabbed",
            "_IsPosed",
            "_Angle",
            "_Stretch",
            "_Squish"
        };

        private static readonly string[] RaycastSuffixes =
        {
            "_Hit",
            "_Ratio",
            "_Distance"
        };

        private static readonly string[] ContactExtendedSuffixes =
        {
            "_SenderType",
            "_SenderLocalPositionX",
            "_SenderLocalPositionY",
            "_SenderLocalPositionZ",
            "_SenderLossyScaleX",
            "_SenderLossyScaleY",
            "_SenderLossyScaleZ",
            "_SenderVelocityX",
            "_SenderVelocityY",
            "_SenderVelocityZ",
            "_SenderVelocityMagnitude",
            "_PointSeparation",
            "_ProximitySpeed"
        };

        public static AvatarAnalysisResult Analyze(VRCAvatarDescriptor descriptor)
        {
            if (descriptor == null) return null;

            var result = new AvatarAnalysisResult
            {
                AvatarDescriptor = descriptor,
                AvatarName = descriptor.gameObject.name,
                RootMenuAsset = descriptor.expressionsMenu,
                ExpressionParametersAsset = descriptor.expressionParameters
            };

            // 1. Collect VRCExpressionParameters
            CollectVrcExpressionParameters(descriptor, result);

            // 2. Collect Dynamics (PhysBone / Contact / Raycast)
            var dynamicsPrefixes = new List<(string prefix, ParameterOriginFlags flag, string[] suffixes, string sourceLabel)>();
            var dynamicsExact = new Dictionary<string, (ParameterOriginFlags flag, List<string> sources)>(StringComparer.Ordinal);
            CollectDynamics(descriptor.gameObject, dynamicsPrefixes, dynamicsExact, result);

            // 3. Collect Modular Avatar Parameters (also build remap lookup)
            var maRemapByTransform = new Dictionary<Transform, Dictionary<string, string>>();
            CollectModularAvatarParameters(descriptor.gameObject, maRemapByTransform, result);

            // 4. Build Menu Tree (VRC ExpressionsMenu + Modular Avatar Menus)
            BuildMenuTree(descriptor, maRemapByTransform, result);

            // 5. Collect & Analyze Animator Controllers (Descriptor + MA MergeAnimator)
            CollectAndAnalyzeAnimators(descriptor, maRemapByTransform, result);

            // 6. Collect & Analyze MA MergeBlendTrees
            CollectAndAnalyzeMergeBlendTrees(descriptor.gameObject, maRemapByTransform, result);

            // 6.5. Analyze AnimationClip impacts (toggled objects, BlendShapes, Materials, Shader props) per layer & DBT branch
            PopulateAnimationImpacts(descriptor, result);

            // 7. Apply Built-in & Dynamics classification to all discovered parameters
            ApplyBuiltInAndDynamicsFlags(dynamicsPrefixes, dynamicsExact, result);

            // 8. Link Menus <-> Parameters <-> Layers & Classify Unused items
            FinalizeCrossReferencesAndClassification(result);

            return result;
        }

        private static ParameterRecord GetOrCreateParam(AvatarAnalysisResult result, string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            if (!result.Parameters.TryGetValue(name, out var rec))
            {
                rec = new ParameterRecord { Name = name };
                result.Parameters[name] = rec;
            }
            return rec;
        }

        public static int GetVrcParamBitCost(VRCExpressionParameters.Parameter p)
        {
            if (p == null) return 0;
#if AVCLEANER_VRCSDK_3_10_6
            return p.GetBitWidthByType();
#else
            return p.valueType == VRCExpressionParameters.ValueType.Bool ? 1 : 8;
#endif
        }

        private static void CollectVrcExpressionParameters(VRCAvatarDescriptor descriptor, AvatarAnalysisResult result)
        {
            var expParams = descriptor.expressionParameters;
            if (expParams == null || expParams.parameters == null) return;

            for (int i = 0; i < expParams.parameters.Length; i++)
            {
                var p = expParams.parameters[i];
                if (p == null || string.IsNullOrEmpty(p.name)) continue;

                var rec = GetOrCreateParam(result, p.name);
                rec.Origins |= ParameterOriginFlags.ExpressionParam;
                rec.InVrcExpressionParams = true;
                rec.VrcExpressionParamIndex = i;
                rec.ValueType = p.valueType;
                rec.NetworkSynced = p.networkSynced;
                rec.Saved = p.saved;
                rec.DefaultValue = p.defaultValue;
                rec.BitCost = GetVrcParamBitCost(p);
            }
        }

        private static void CollectDynamics(
            GameObject avatarRoot,
            List<(string prefix, ParameterOriginFlags flag, string[] suffixes, string sourceLabel)> prefixes,
            Dictionary<string, (ParameterOriginFlags flag, List<string> sources)> exacts,
            AvatarAnalysisResult result)
        {
            foreach (var pb in avatarRoot.GetComponentsInChildren<VRCPhysBone>(true))
            {
                if (pb == null || !pb.gameObject.activeInHierarchy || !pb.enabled) continue;
                if (string.IsNullOrWhiteSpace(pb.parameter)) continue;
                string p = pb.parameter.Trim();
                prefixes.Add((p, ParameterOriginFlags.PhysBone, PhysBoneSuffixes, $"PhysBone: {pb.gameObject.name}"));
            }

            foreach (var contact in avatarRoot.GetComponentsInChildren<VRCContactReceiver>(true))
            {
                if (contact == null || !contact.gameObject.activeInHierarchy || !contact.enabled) continue;
                if (string.IsNullOrWhiteSpace(contact.parameter)) continue;
                string p = contact.parameter.Trim();
                if (!exacts.TryGetValue(p, out var entry))
                {
                    entry = (ParameterOriginFlags.ContactReceiver, new List<string>());
                    exacts[p] = entry;
                }
                entry.sources.Add($"Contact: {contact.gameObject.name}");
                prefixes.Add((p, ParameterOriginFlags.ContactReceiver, ContactExtendedSuffixes, $"Contact: {contact.gameObject.name}"));
            }

#if AVCLEANER_VRCSDK_3_10_3
            foreach (var raycast in avatarRoot.GetComponentsInChildren<VRCRaycast>(true))
            {
                if (raycast == null || !raycast.gameObject.activeInHierarchy || !raycast.enabled) continue;
                if (string.IsNullOrWhiteSpace(raycast.Parameter)) continue;
                string p = raycast.Parameter.Trim();
                prefixes.Add((p, ParameterOriginFlags.VrcRaycast, RaycastSuffixes, $"Raycast: {raycast.gameObject.name}"));
            }
#endif
        }

        private static void CollectModularAvatarParameters(
            GameObject avatarRoot,
            Dictionary<Transform, Dictionary<string, string>> maRemapByTransform,
            AvatarAnalysisResult result)
        {
#if AVCLEANER_MODULAR_AVATAR
            foreach (var maParams in avatarRoot.GetComponentsInChildren<ModularAvatarParameters>(true))
            {
                if (maParams == null || !maParams.gameObject.activeInHierarchy || !maParams.enabled) continue;
                if (maParams.parameters == null) continue;

                var remapMap = new Dictionary<string, string>(StringComparer.Ordinal);
                for (int i = 0; i < maParams.parameters.Count; i++)
                {
                    var cfg = maParams.parameters[i];
                    if (string.IsNullOrEmpty(cfg.nameOrPrefix)) continue;

                    string effectiveName = !string.IsNullOrEmpty(cfg.remapTo) ? cfg.remapTo : cfg.nameOrPrefix;
                    if (!string.IsNullOrEmpty(cfg.remapTo) && !cfg.isPrefix)
                    {
                        remapMap[cfg.nameOrPrefix] = cfg.remapTo;
                    }

                    if (cfg.isPrefix) continue; // Prefix remapping does not declare a concrete parameter itself

                    var rec = GetOrCreateParam(result, effectiveName);
                    rec.Origins |= ParameterOriginFlags.MaParameter;

                    bool isSynced = cfg.syncType != ParameterSyncType.NotSynced && !cfg.localOnly;
                    int bitCost = 0;
                    if (cfg.syncType == ParameterSyncType.Bool) bitCost = 1;
                    else if (cfg.syncType == ParameterSyncType.Int || cfg.syncType == ParameterSyncType.Float)
                    {
                        bitCost = cfg.bitWidth > 0 ? Mathf.Clamp(cfg.bitWidth, 2, 8) : 8;
                    }

                    rec.MaEntries.Add(new MaParameterEntryRef
                    {
                        SourceObject = maParams.gameObject,
                        Component = maParams,
                        Config = cfg,
                        EntryIndex = i,
                        EffectiveName = effectiveName,
                        IsSynced = isSynced,
                        BitCost = isSynced ? bitCost : 0
                    });
                }

                if (remapMap.Count > 0)
                {
                    maRemapByTransform[maParams.transform] = remapMap;
                }
            }
#endif
        }

        private static string ResolveMaParameterName(
            Transform contextTransform,
            string rawName,
            Dictionary<Transform, Dictionary<string, string>> maRemapByTransform)
        {
            if (string.IsNullOrEmpty(rawName) || contextTransform == null || maRemapByTransform.Count == 0)
            {
                return rawName;
            }

            string current = rawName;
            Transform t = contextTransform;
            while (t != null)
            {
                if (maRemapByTransform.TryGetValue(t, out var map) && map.TryGetValue(current, out var remapped))
                {
                    current = remapped;
                }
                t = t.parent;
            }
            return current;
        }

        private static void BuildMenuTree(
            VRCAvatarDescriptor descriptor,
            Dictionary<Transform, Dictionary<string, string>> maRemapByTransform,
            AvatarAnalysisResult result)
        {
            int nextId = 1;
            string NextId(string prefix) => $"{prefix}_{nextId++}";

            var rootNode = new MenuItemNode
            {
                Id = NextId("ROOT"),
                Name = descriptor.expressionsMenu != null ? descriptor.expressionsMenu.name : "(Root Menu 未設定)",
                SourceKind = MenuNodeSourceKind.VrcRootMenu,
                ControlType = VRCExpressionsMenu.Control.ControlType.SubMenu,
                SourceMenuAsset = descriptor.expressionsMenu,
                TargetSubMenuAsset = descriptor.expressionsMenu,
                IsExpanded = true
            };
            result.MenuTreeRoot = rootNode;
            result.MenuNodesById[rootNode.Id] = rootNode;

            // Track nodes by VRCExpressionsMenu asset so MA MenuInstallers targeting a specific submenu can attach there
            var nodesByMenuAsset = new Dictionary<VRCExpressionsMenu, List<MenuItemNode>>();
            if (descriptor.expressionsMenu != null)
            {
                nodesByMenuAsset[descriptor.expressionsMenu] = new List<MenuItemNode> { rootNode };
                var visited = new HashSet<VRCExpressionsMenu> { descriptor.expressionsMenu };
                WalkVrcMenuAsset(descriptor.expressionsMenu, rootNode, null, visited, nodesByMenuAsset, maRemapByTransform, result, NextId);
            }

#if AVCLEANER_MODULAR_AVATAR
            var installers = descriptor.gameObject.GetComponentsInChildren<ModularAvatarMenuInstaller>(true);
            foreach (var installer in installers)
            {
                if (installer == null || !installer.gameObject.activeInHierarchy || !installer.enabled) continue;

                // Determine target parent node
                MenuItemNode targetParent = rootNode;
                if (installer.installTargetMenu != null &&
                    nodesByMenuAsset.TryGetValue(installer.installTargetMenu, out var targets) &&
                    targets.Count > 0)
                {
                    targetParent = targets[0];
                }

                // Case A: installer specifies menuToAppend asset
                if (installer.menuToAppend != null)
                {
                    var installerNode = new MenuItemNode
                    {
                        Id = NextId("MA_INST"),
                        Name = $"{installer.gameObject.name} ({installer.menuToAppend.name})",
                        SourceKind = MenuNodeSourceKind.MaMenuInstaller,
                        ControlType = VRCExpressionsMenu.Control.ControlType.SubMenu,
                        SourceGameObject = installer.gameObject,
                        MaInstaller = installer,
                        TargetSubMenuAsset = installer.menuToAppend,
                        Parent = targetParent,
                        IsExpanded = true
                    };
                    targetParent.Children.Add(installerNode);
                    result.MenuNodesById[installerNode.Id] = installerNode;

                    var visited = new HashSet<VRCExpressionsMenu> { installer.menuToAppend };
                    WalkVrcMenuAsset(installer.menuToAppend, installerNode, installer.transform, visited, nodesByMenuAsset, maRemapByTransform, result, NextId);
                }
                else
                {
                    // Case B: installer installs MenuItem / MenuGroup on its own GameObject
                    var ownMenuItem = installer.GetComponent<ModularAvatarMenuItem>();
                    var ownMenuGroup = installer.GetComponent<ModularAvatarMenuGroup>();

                    if (ownMenuItem != null && ownMenuItem.enabled)
                    {
                        WalkMaMenuItem(ownMenuItem, installer, targetParent, nodesByMenuAsset, maRemapByTransform, result, NextId);
                    }
                    else if (ownMenuGroup != null && ownMenuGroup.enabled)
                    {
                        WalkMaMenuGroup(ownMenuGroup, installer, targetParent, nodesByMenuAsset, maRemapByTransform, result, NextId);
                    }
                    else
                    {
                        // Installer with no menuToAppend and no local item: check immediate children for MA MenuItems
                        var installerNode = new MenuItemNode
                        {
                            Id = NextId("MA_INST"),
                            Name = installer.gameObject.name,
                            SourceKind = MenuNodeSourceKind.MaMenuInstaller,
                            ControlType = VRCExpressionsMenu.Control.ControlType.SubMenu,
                            SourceGameObject = installer.gameObject,
                            MaInstaller = installer,
                            Parent = targetParent,
                            IsExpanded = true
                        };
                        WalkMaChildren(installer.gameObject, installerNode, nodesByMenuAsset, maRemapByTransform, result, NextId);
                        if (installerNode.Children.Count > 0)
                        {
                            targetParent.Children.Add(installerNode);
                            result.MenuNodesById[installerNode.Id] = installerNode;
                        }
                    }
                }
            }
#endif
        }

        private static void WalkVrcMenuAsset(
            VRCExpressionsMenu menuAsset,
            MenuItemNode parentNode,
            Transform maContextTransform,
            HashSet<VRCExpressionsMenu> activePathVisited,
            Dictionary<VRCExpressionsMenu, List<MenuItemNode>> nodesByMenuAsset,
            Dictionary<Transform, Dictionary<string, string>> maRemapByTransform,
            AvatarAnalysisResult result,
            Func<string, string> nextId)
        {
            if (menuAsset == null || menuAsset.controls == null) return;

            for (int i = 0; i < menuAsset.controls.Count; i++)
            {
                var ctrl = menuAsset.controls[i];
                if (ctrl == null) continue;

                var node = new MenuItemNode
                {
                    Id = nextId("VRC_CTRL"),
                    Name = string.IsNullOrEmpty(ctrl.name) ? $"(Unnamed #{i})" : ctrl.name,
                    SourceKind = MenuNodeSourceKind.VrcControl,
                    ControlType = ctrl.type,
                    Icon = ctrl.icon,
                    SourceMenuAsset = menuAsset,
                    ControlIndex = i,
                    TargetSubMenuAsset = ctrl.type == VRCExpressionsMenu.Control.ControlType.SubMenu ? ctrl.subMenu : null,
                    Parent = parentNode,
                    IsExpanded = true
                };

                ExtractControlParameters(ctrl, node, maContextTransform, maRemapByTransform, result);

                parentNode.Children.Add(node);
                result.MenuNodesById[node.Id] = node;
                result.TotalMenuControlCount++;

                if (ctrl.type == VRCExpressionsMenu.Control.ControlType.SubMenu && ctrl.subMenu != null)
                {
                    if (!nodesByMenuAsset.TryGetValue(ctrl.subMenu, out var list))
                    {
                        list = new List<MenuItemNode>();
                        nodesByMenuAsset[ctrl.subMenu] = list;
                    }
                    list.Add(node);

                    if (!activePathVisited.Contains(ctrl.subMenu))
                    {
                        activePathVisited.Add(ctrl.subMenu);
                        WalkVrcMenuAsset(ctrl.subMenu, node, maContextTransform, activePathVisited, nodesByMenuAsset, maRemapByTransform, result, nextId);
                        activePathVisited.Remove(ctrl.subMenu);
                    }
                    else
                    {
                        result.Warnings.Add($"循環サブメニュー参照を検出しました: {menuAsset.name} -> {ctrl.subMenu.name}");
                    }
                }
            }
        }

#if AVCLEANER_MODULAR_AVATAR
        private static void WalkMaMenuItem(
            ModularAvatarMenuItem item,
            ModularAvatarMenuInstaller owningInstaller,
            MenuItemNode parentNode,
            Dictionary<VRCExpressionsMenu, List<MenuItemNode>> nodesByMenuAsset,
            Dictionary<Transform, Dictionary<string, string>> maRemapByTransform,
            AvatarAnalysisResult result,
            Func<string, string> nextId)
        {
            if (item == null || !item.gameObject.activeInHierarchy || !item.enabled) return;

            var ctrl = item.Control ?? new VRCExpressionsMenu.Control();
            string displayName = !string.IsNullOrEmpty(item.label) ? item.label : item.gameObject.name;

            var node = new MenuItemNode
            {
                Id = nextId("MA_ITEM"),
                Name = displayName,
                SourceKind = MenuNodeSourceKind.MaMenuItem,
                ControlType = ctrl.type,
                Icon = ctrl.icon,
                SourceGameObject = item.gameObject,
                MaMenuItem = item,
                MaInstaller = owningInstaller,
                TargetSubMenuAsset = (ctrl.type == VRCExpressionsMenu.Control.ControlType.SubMenu && item.MenuSource == SubmenuSource.MenuAsset)
                    ? ctrl.subMenu
                    : null,
                Parent = parentNode,
                IsExpanded = true
            };

            // Detect MA reactive components on this GameObject
            DetectMaReactiveComponents(item.gameObject, node);

            ExtractControlParameters(ctrl, node, item.transform, maRemapByTransform, result);

            parentNode.Children.Add(node);
            result.MenuNodesById[node.Id] = node;
            result.TotalMenuControlCount++;

            if (ctrl.type == VRCExpressionsMenu.Control.ControlType.SubMenu)
            {
                if (item.MenuSource == SubmenuSource.MenuAsset && ctrl.subMenu != null)
                {
                    if (!nodesByMenuAsset.TryGetValue(ctrl.subMenu, out var list))
                    {
                        list = new List<MenuItemNode>();
                        nodesByMenuAsset[ctrl.subMenu] = list;
                    }
                    list.Add(node);

                    var visited = new HashSet<VRCExpressionsMenu> { ctrl.subMenu };
                    WalkVrcMenuAsset(ctrl.subMenu, node, item.transform, visited, nodesByMenuAsset, maRemapByTransform, result, nextId);
                }
                else if (item.MenuSource == SubmenuSource.Children)
                {
                    var childrenRoot = item.menuSource_otherObjectChildren != null
                        ? item.menuSource_otherObjectChildren
                        : item.gameObject;
                    WalkMaChildren(childrenRoot, node, nodesByMenuAsset, maRemapByTransform, result, nextId);
                }
            }
        }

        private static void WalkMaMenuGroup(
            ModularAvatarMenuGroup group,
            ModularAvatarMenuInstaller owningInstaller,
            MenuItemNode parentNode,
            Dictionary<VRCExpressionsMenu, List<MenuItemNode>> nodesByMenuAsset,
            Dictionary<Transform, Dictionary<string, string>> maRemapByTransform,
            AvatarAnalysisResult result,
            Func<string, string> nextId)
        {
            if (group == null || !group.gameObject.activeInHierarchy || !group.enabled) return;

            var groupNode = new MenuItemNode
            {
                Id = nextId("MA_GRP"),
                Name = group.gameObject.name,
                SourceKind = MenuNodeSourceKind.MaMenuGroup,
                ControlType = VRCExpressionsMenu.Control.ControlType.SubMenu,
                SourceGameObject = group.gameObject,
                MaMenuGroup = group,
                MaInstaller = owningInstaller,
                Parent = parentNode,
                IsExpanded = true
            };

            var targetObj = group.targetObject != null ? group.targetObject : group.gameObject;
            WalkMaChildren(targetObj, groupNode, nodesByMenuAsset, maRemapByTransform, result, nextId);

            parentNode.Children.Add(groupNode);
            result.MenuNodesById[groupNode.Id] = groupNode;
        }

        private static void WalkMaChildren(
            GameObject parentObj,
            MenuItemNode parentNode,
            Dictionary<VRCExpressionsMenu, List<MenuItemNode>> nodesByMenuAsset,
            Dictionary<Transform, Dictionary<string, string>> maRemapByTransform,
            AvatarAnalysisResult result,
            Func<string, string> nextId)
        {
            if (parentObj == null) return;
            var t = parentObj.transform;
            for (int i = 0; i < t.childCount; i++)
            {
                var child = t.GetChild(i).gameObject;
                if (!child.activeInHierarchy) continue;

                // Skip objects with their own MenuInstaller (they are handled as top-level installers)
                var childInstaller = child.GetComponent<ModularAvatarMenuInstaller>();
                if (childInstaller != null && childInstaller.enabled) continue;

                var menuItem = child.GetComponent<ModularAvatarMenuItem>();
                if (menuItem != null && menuItem.enabled)
                {
                    WalkMaMenuItem(menuItem, null, parentNode, nodesByMenuAsset, maRemapByTransform, result, nextId);
                    continue;
                }

                var menuGroup = child.GetComponent<ModularAvatarMenuGroup>();
                if (menuGroup != null && menuGroup.enabled)
                {
                    WalkMaMenuGroup(menuGroup, null, parentNode, nodesByMenuAsset, maRemapByTransform, result, nextId);
                }
            }
        }

        private static void DetectMaReactiveComponents(GameObject go, MenuItemNode node)
        {
            if (go == null) return;
            foreach (var comp in go.GetComponents<Component>())
            {
                if (comp == null) continue;
                if (comp is ReactiveComponent)
                {
                    node.HasMaReactiveComponents = true;
                    node.MaReactiveComponentNames.Add(comp.GetType().Name);
                }
            }
        }
#endif

        private static void ExtractControlParameters(
            VRCExpressionsMenu.Control ctrl,
            MenuItemNode node,
            Transform maContextTransform,
            Dictionary<Transform, Dictionary<string, string>> maRemapByTransform,
            AvatarAnalysisResult result)
        {
            if (ctrl == null) return;

            // Main parameter
            if (ctrl.parameter != null && !string.IsNullOrEmpty(ctrl.parameter.name))
            {
                string paramName = ResolveMaParameterName(maContextTransform, ctrl.parameter.name, maRemapByTransform);
                node.DirectParameters.Add(paramName);
                node.ParamBindings.Add(new MenuParamBinding
                {
                    ParameterName = paramName,
                    Role = "Main",
                    Value = ctrl.value
                });
                var rec = GetOrCreateParam(result, paramName);
                rec.Origins |= ParameterOriginFlags.MenuControl;
                rec.UsedByMenuIds.Add(node.Id);
            }

            // SubParameters based on ControlType
            int maxSubParams = 0;
            switch (ctrl.type)
            {
                case VRCExpressionsMenu.Control.ControlType.RadialPuppet:
                    maxSubParams = 1;
                    break;
                case VRCExpressionsMenu.Control.ControlType.TwoAxisPuppet:
                    maxSubParams = 2;
                    break;
                case VRCExpressionsMenu.Control.ControlType.FourAxisPuppet:
                    maxSubParams = 4;
                    break;
            }

            if (maxSubParams > 0 && ctrl.subParameters != null)
            {
                int count = Mathf.Min(maxSubParams, ctrl.subParameters.Length);
                for (int i = 0; i < count; i++)
                {
                    var sp = ctrl.subParameters[i];
                    if (sp == null || string.IsNullOrEmpty(sp.name)) continue;

                    string paramName = ResolveMaParameterName(maContextTransform, sp.name, maRemapByTransform);
                    node.DirectParameters.Add(paramName);
                    node.ParamBindings.Add(new MenuParamBinding
                    {
                        ParameterName = paramName,
                        Role = $"Sub{i}",
                        Value = 0f
                    });
                    var rec = GetOrCreateParam(result, paramName);
                    rec.Origins |= ParameterOriginFlags.MenuControl;
                    rec.UsedByMenuIds.Add(node.Id);
                }
            }
        }

        private static void CollectAndAnalyzeAnimators(
            VRCAvatarDescriptor descriptor,
            Dictionary<Transform, Dictionary<string, string>> maRemapByTransform,
            AvatarAnalysisResult result)
        {
            int nextCtrlId = 1;
            var layerControlTargets = new List<(VRC_AnimatorLayerControl.BlendableLayer playable, int layerIndex)>();

            // Descriptor Base Animation Layers
            if (descriptor.baseAnimationLayers != null)
            {
                for (int i = 0; i < descriptor.baseAnimationLayers.Length; i++)
                {
                    var layer = descriptor.baseAnimationLayers[i];
                    if (layer.isDefault || !(layer.animatorController is AnimatorController ac)) continue;

                    var info = new ControllerSourceInfo
                    {
                        Id = $"CTRL_{nextCtrlId++}",
                        Controller = ac,
                        SourceLabel = $"{layer.type} ({ac.name})",
                        LayerType = layer.type,
                        IsSpecialLayer = false,
                        DescriptorLayerIndex = i,
                        IsModularAvatar = false
                    };
                    result.Controllers.Add(info);
                    AnalyzeController(info, null, maRemapByTransform, layerControlTargets, result);
                }
            }

            // Descriptor Special Animation Layers
            if (descriptor.specialAnimationLayers != null)
            {
                for (int i = 0; i < descriptor.specialAnimationLayers.Length; i++)
                {
                    var layer = descriptor.specialAnimationLayers[i];
                    if (layer.isDefault || !(layer.animatorController is AnimatorController ac)) continue;

                    var info = new ControllerSourceInfo
                    {
                        Id = $"CTRL_{nextCtrlId++}",
                        Controller = ac,
                        SourceLabel = $"{layer.type} [Special] ({ac.name})",
                        LayerType = layer.type,
                        IsSpecialLayer = true,
                        DescriptorLayerIndex = i,
                        IsModularAvatar = false
                    };
                    result.Controllers.Add(info);
                    AnalyzeController(info, null, maRemapByTransform, layerControlTargets, result);
                }
            }

#if AVCLEANER_MODULAR_AVATAR
            var mergeAnimators = descriptor.gameObject.GetComponentsInChildren<ModularAvatarMergeAnimator>(true);
            foreach (var ma in mergeAnimators)
            {
                if (ma == null || !ma.gameObject.activeInHierarchy || !ma.enabled) continue;
                if (!(ma.animator is AnimatorController ac)) continue;

                var info = new ControllerSourceInfo
                {
                    Id = $"CTRL_{nextCtrlId++}",
                    Controller = ac,
                    SourceLabel = $"[MA {ma.layerType}] {ma.gameObject.name} ({ac.name})",
                    LayerType = ma.layerType,
                    IsSpecialLayer = false,
                    IsModularAvatar = true,
                    SourceGameObject = ma.gameObject,
                    MaMergeAnimator = ma
                };
                result.Controllers.Add(info);
                AnalyzeController(info, ma.transform, maRemapByTransform, layerControlTargets, result);
            }
#endif

            // Mark layers targeted by VRCAnimatorLayerControl
            foreach (var target in layerControlTargets)
            {
                var matchingType = MapBlendableLayerToAnimLayerType(target.playable);
                foreach (var ctrl in result.Controllers)
                {
                    if (ctrl.IsModularAvatar) continue; // LayerControl indices apply to base controller layers
                    if (ctrl.LayerType == matchingType && target.layerIndex >= 0 && target.layerIndex < ctrl.Layers.Count)
                    {
                        ctrl.Layers[target.layerIndex].TargetedByLayerControl = true;
                    }
                }
            }
        }

        private static VRCAvatarDescriptor.AnimLayerType MapBlendableLayerToAnimLayerType(VRC_AnimatorLayerControl.BlendableLayer playable)
        {
            switch (playable)
            {
                case VRC_AnimatorLayerControl.BlendableLayer.Action: return VRCAvatarDescriptor.AnimLayerType.Action;
                case VRC_AnimatorLayerControl.BlendableLayer.Additive: return VRCAvatarDescriptor.AnimLayerType.Additive;
                case VRC_AnimatorLayerControl.BlendableLayer.FX: return VRCAvatarDescriptor.AnimLayerType.FX;
                case VRC_AnimatorLayerControl.BlendableLayer.Gesture: return VRCAvatarDescriptor.AnimLayerType.Gesture;
                default: return VRCAvatarDescriptor.AnimLayerType.FX;
            }
        }

        private static void AnalyzeController(
            ControllerSourceInfo ctrlInfo,
            Transform maContextTransform,
            Dictionary<Transform, Dictionary<string, string>> maRemapByTransform,
            List<(VRC_AnimatorLayerControl.BlendableLayer playable, int layerIndex)> layerControlTargets,
            AvatarAnalysisResult result)
        {
            var ac = ctrlInfo.Controller;
            if (ac == null) return;

            // Collect controller parameter definitions
            foreach (var p in ac.parameters)
            {
                if (string.IsNullOrEmpty(p.name)) continue;
                string effectiveName = ResolveMaParameterName(maContextTransform, p.name, maRemapByTransform);
                var rec = GetOrCreateParam(result, effectiveName);
                rec.Origins |= ParameterOriginFlags.AnimatorParam;
                rec.AnimatorDefinitions.Add(new ControllerParameterRef
                {
                    ControllerInfo = ctrlInfo,
                    ParameterName = p.name, // keep raw name inside this controller for removal
                    ParameterType = p.type
                });
            }

            // Collect layers
            var layers = ac.layers;
            for (int li = 0; li < layers.Length; li++)
            {
                var layer = layers[li];
                var layerRec = new AnimatorLayerRecord
                {
                    Id = $"{ctrlInfo.Id}_L{li}",
                    ControllerInfo = ctrlInfo,
                    LayerIndex = li,
                    LayerName = string.IsNullOrEmpty(layer.name) ? $"Layer {li}" : layer.name,
                    DefaultWeight = li == 0 ? 1f : layer.defaultWeight
                };

                if (layer.stateMachine != null)
                {
                    var visitedSM = new HashSet<AnimatorStateMachine>();
                    WalkStateMachine(layer.stateMachine, layerRec, maContextTransform, maRemapByTransform, visitedSM, layerControlTargets, result);
                }

                // Determine if this is a shared Direct BlendTree layer (e.g., 1-state Direct BlendTree with multiple distinct parameters)
                if (layerRec.DirectBlendTreeBranches.Count >= 2)
                {
                    var distinctBranchParams = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var br in layerRec.DirectBlendTreeBranches)
                    {
                        foreach (var bp in br.AllParameters)
                        {
                            distinctBranchParams.Add(bp);
                        }
                    }
                    if (distinctBranchParams.Count >= 2)
                    {
                        layerRec.IsSharedDirectBlendTreeLayer = true;
                    }
                }

                ctrlInfo.Layers.Add(layerRec);
                result.LayersById[layerRec.Id] = layerRec;
                result.AllLayers.Add(layerRec);

                // Register parameter usages into ParameterRecords
                foreach (var kvp in layerRec.ParameterUsageDetails)
                {
                    var rec = GetOrCreateParam(result, kvp.Key);
                    rec.LayerUsages.Add(new ParameterUsageInLayer
                    {
                        Layer = layerRec,
                        UsageKinds = kvp.Value.OrderBy(s => s).ToList()
                    });
                }

                foreach (var drivenParam in layerRec.DrivenParameters)
                {
                    var rec = GetOrCreateParam(result, drivenParam);
                    rec.Origins |= ParameterOriginFlags.ParameterDriverWrite;
                    rec.DrivenByLayerIds.Add(layerRec.Id);
                    if (!layerRec.ParameterUsageDetails.ContainsKey(drivenParam))
                    {
                        rec.LayerUsages.Add(new ParameterUsageInLayer
                        {
                            Layer = layerRec,
                            UsageKinds = new List<string> { "Driver(Write)" }
                        });
                    }
                }
            }
        }

        private static void WalkStateMachine(
            AnimatorStateMachine sm,
            AnimatorLayerRecord layerRec,
            Transform maContextTransform,
            Dictionary<Transform, Dictionary<string, string>> maRemapByTransform,
            HashSet<AnimatorStateMachine> visitedSM,
            List<(VRC_AnimatorLayerControl.BlendableLayer playable, int layerIndex)> layerControlTargets,
            AvatarAnalysisResult result)
        {
            if (sm == null || !visitedSM.Add(sm)) return;

            // StateMachineBehaviours on StateMachine
            InspectBehaviours(sm.behaviours, layerRec, maContextTransform, maRemapByTransform, layerControlTargets, result);

            // AnyState transitions
            InspectTransitions(sm.anyStateTransitions, layerRec, maContextTransform, maRemapByTransform, result);

            // Entry transitions
            InspectTransitions(sm.entryTransitions, layerRec, maContextTransform, maRemapByTransform, result);

            // States
            if (sm.states != null)
            {
                foreach (var childState in sm.states)
                {
                    var st = childState.state;
                    if (st == null) continue;
                    layerRec.StateCount++;

                    InspectTransitions(st.transitions, layerRec, maContextTransform, maRemapByTransform, result);
                    InspectBehaviours(st.behaviours, layerRec, maContextTransform, maRemapByTransform, layerControlTargets, result);

                    if (st.speedParameterActive && !string.IsNullOrEmpty(st.speedParameter))
                    {
                        RegisterLayerParam(st.speedParameter, "StateParam(Speed)", ParameterOriginFlags.AnimatorStateParam, layerRec, maContextTransform, maRemapByTransform, result);
                    }
                    if (st.mirrorParameterActive && !string.IsNullOrEmpty(st.mirrorParameter))
                    {
                        RegisterLayerParam(st.mirrorParameter, "StateParam(Mirror)", ParameterOriginFlags.AnimatorStateParam, layerRec, maContextTransform, maRemapByTransform, result);
                    }
                    if (st.cycleOffsetParameterActive && !string.IsNullOrEmpty(st.cycleOffsetParameter))
                    {
                        RegisterLayerParam(st.cycleOffsetParameter, "StateParam(CycleOffset)", ParameterOriginFlags.AnimatorStateParam, layerRec, maContextTransform, maRemapByTransform, result);
                    }
                    if (st.timeParameterActive && !string.IsNullOrEmpty(st.timeParameter))
                    {
                        RegisterLayerParam(st.timeParameter, "StateParam(Time)", ParameterOriginFlags.AnimatorStateParam, layerRec, maContextTransform, maRemapByTransform, result);
                    }

                    if (st.motion is BlendTree bt)
                    {
                        var visitedBT = new HashSet<BlendTree>();
                        WalkBlendTree(bt, layerRec, null, maContextTransform, maRemapByTransform, visitedBT, true, result);
                    }
                }
            }

            // Child StateMachines
            if (sm.stateMachines != null)
            {
                foreach (var childSm in sm.stateMachines)
                {
                    if (childSm.stateMachine == null) continue;
                    InspectTransitions(sm.GetStateMachineTransitions(childSm.stateMachine), layerRec, maContextTransform, maRemapByTransform, result);
                    WalkStateMachine(childSm.stateMachine, layerRec, maContextTransform, maRemapByTransform, visitedSM, layerControlTargets, result);
                }
            }
        }

        private static void InspectTransitions(
            AnimatorTransitionBase[] transitions,
            AnimatorLayerRecord layerRec,
            Transform maContextTransform,
            Dictionary<Transform, Dictionary<string, string>> maRemapByTransform,
            AvatarAnalysisResult result)
        {
            if (transitions == null) return;
            foreach (var tr in transitions)
            {
                if (tr == null || tr.conditions == null) continue;
                foreach (var cond in tr.conditions)
                {
                    if (string.IsNullOrEmpty(cond.parameter)) continue;
                    RegisterLayerParam(cond.parameter, "Transition", ParameterOriginFlags.AnimatorTransition, layerRec, maContextTransform, maRemapByTransform, result);
                }
            }
        }

        private static void InspectBehaviours(
            StateMachineBehaviour[] behaviours,
            AnimatorLayerRecord layerRec,
            Transform maContextTransform,
            Dictionary<Transform, Dictionary<string, string>> maRemapByTransform,
            List<(VRC_AnimatorLayerControl.BlendableLayer playable, int layerIndex)> layerControlTargets,
            AvatarAnalysisResult result)
        {
            if (behaviours == null) return;
            foreach (var b in behaviours)
            {
                if (b == null) continue;

                if (b is VRCAvatarParameterDriver driver && driver.parameters != null)
                {
                    var written = new List<string>();
                    foreach (var p in driver.parameters)
                    {
                        if (!string.IsNullOrEmpty(p.name))
                        {
                            string destName = ResolveMaParameterName(maContextTransform, p.name, maRemapByTransform);
                            layerRec.DrivenParameters.Add(destName);
                            GetOrCreateParam(result, destName);
                            if (!written.Contains(destName)) written.Add(destName);
                        }

                        if (p.type == VRC_AvatarParameterDriver.ChangeType.Copy && !string.IsNullOrEmpty(p.source))
                        {
                            string srcName = ResolveMaParameterName(maContextTransform, p.source, maRemapByTransform);
                            layerRec.AddParamUsage(srcName, "Driver(Read)");
                            var rec = GetOrCreateParam(result, srcName);
                            rec.Origins |= ParameterOriginFlags.ParameterDriverRead;
                            rec.ReadByDriverInLayerIds.Add(layerRec.Id);
                        }
                    }
                    if (written.Count > 0)
                    {
                        AddUnique(layerRec.Impact.SpecialBehaviours, $"ParameterDriver → {string.Join(", ", written.Take(3))}{(written.Count > 3 ? " ..." : "")}");
                    }
                }
                else if (b is VRCAnimatorLayerControl lc)
                {
                    layerControlTargets.Add((lc.playable, lc.layer));
                    AddUnique(layerRec.Impact.SpecialBehaviours, $"LayerControl ({lc.playable} L{lc.layer} → {lc.goalWeight:0.##})");
                }
                else if (b is VRCAnimatorTrackingControl)
                {
                    AddUnique(layerRec.Impact.SpecialBehaviours, "TrackingControl (頭/手/目等のトラッキング切替)");
                }
                else if (b is VRCAnimatorLocomotionControl)
                {
                    AddUnique(layerRec.Impact.SpecialBehaviours, "LocomotionControl (移動ロック切替)");
                }
                else if (b is VRCAnimatorTemporaryPoseSpace)
                {
                    AddUnique(layerRec.Impact.SpecialBehaviours, "TemporaryPoseSpace (一時ポーズ空間)");
                }
                else if (b is VRCPlayableLayerControl plc)
                {
                    AddUnique(layerRec.Impact.SpecialBehaviours, $"PlayableLayerControl ({plc.layer} → {plc.goalWeight:0.##})");
                }
                else if (b is VRCAnimatorPlayAudio)
                {
                    AddUnique(layerRec.Impact.SpecialBehaviours, "PlayAudio (音声再生)");
                }
            }
        }

        private static void RegisterLayerParam(
            string rawParamName,
            string usageKind,
            ParameterOriginFlags flag,
            AnimatorLayerRecord layerRec,
            Transform maContextTransform,
            Dictionary<Transform, Dictionary<string, string>> maRemapByTransform,
            AvatarAnalysisResult result)
        {
            string effectiveName = ResolveMaParameterName(maContextTransform, rawParamName, maRemapByTransform);
            layerRec.AddParamUsage(effectiveName, usageKind);
            var rec = GetOrCreateParam(result, effectiveName);
            if (rec != null)
            {
                rec.Origins |= flag;
            }
        }

        private static void WalkBlendTree(
            BlendTree bt,
            AnimatorLayerRecord layerRec,
            MergeBlendTreeRef mergeBtRef,
            Transform maContextTransform,
            Dictionary<Transform, Dictionary<string, string>> maRemapByTransform,
            HashSet<BlendTree> visitedBT,
            bool captureDirectBranches,
            AvatarAnalysisResult result)
        {
            if (bt == null || !visitedBT.Add(bt)) return;

            var children = bt.children;

            if (bt.blendType == BlendTreeType.Direct)
            {
                for (int i = 0; i < children.Length; i++)
                {
                    var child = children[i];
                    string directParam = string.IsNullOrEmpty(child.directBlendParameter)
                        ? string.Empty
                        : ResolveMaParameterName(maContextTransform, child.directBlendParameter, maRemapByTransform);

                    var nestedParams = new HashSet<string>(StringComparer.Ordinal);
                    if (child.motion is BlendTree childBt)
                    {
                        CollectNestedBlendTreeParams(childBt, maContextTransform, maRemapByTransform, new HashSet<BlendTree>(visitedBT), nestedParams);
                    }

                    // Register parameters on owner
                    if (!string.IsNullOrEmpty(directParam))
                    {
                        if (layerRec != null)
                        {
                            RegisterLayerParam(child.directBlendParameter, "DirectBT", ParameterOriginFlags.AnimatorBlendTree, layerRec, maContextTransform, maRemapByTransform, result);
                        }
                        if (mergeBtRef != null)
                        {
                            mergeBtRef.ReferencedParameters.Add(directParam);
                            var rec = GetOrCreateParam(result, directParam);
                            rec.Origins |= ParameterOriginFlags.MaMergeBlendTree;
                        }
                    }

                    foreach (var np in nestedParams)
                    {
                        if (layerRec != null)
                        {
                            layerRec.AddParamUsage(np, "BlendTree");
                            var rec = GetOrCreateParam(result, np);
                            rec.Origins |= ParameterOriginFlags.AnimatorBlendTree;
                        }
                        if (mergeBtRef != null)
                        {
                            mergeBtRef.ReferencedParameters.Add(np);
                            var rec = GetOrCreateParam(result, np);
                            rec.Origins |= ParameterOriginFlags.MaMergeBlendTree;
                        }
                    }

                    if (captureDirectBranches)
                    {
                        // If child itself is a Direct BlendTree, recurse into it for leaf branches; otherwise record branch
                        if (child.motion is BlendTree subDirect && subDirect.blendType == BlendTreeType.Direct)
                        {
                            WalkBlendTree(subDirect, layerRec, mergeBtRef, maContextTransform, maRemapByTransform, visitedBT, true, result);
                        }
                        else
                        {
                            string ownerId = layerRec != null ? layerRec.Id : $"MBT_{mergeBtRef?.SourceObject?.GetInstanceID()}";
                            var branchInfo = new DirectBlendTreeBranchInfo
                            {
                                Id = $"{ownerId}_DBT_{bt.GetInstanceID()}_{i}",
                                ParentBlendTree = bt,
                                ChildIndex = i,
                                DirectBlendParameter = directParam,
                                ChildMotion = child.motion,
                                ChildName = child.motion != null ? child.motion.name : $"(Empty Child #{i})",
                                NestedParameters = nestedParams,
                                OwnerLayer = layerRec,
                                OwnerMergeBlendTree = mergeBtRef
                            };

                            if (layerRec != null) layerRec.DirectBlendTreeBranches.Add(branchInfo);
                            if (mergeBtRef != null) mergeBtRef.DirectBranches.Add(branchInfo);
                        }
                    }
                }
            }
            else
            {
                if (!string.IsNullOrEmpty(bt.blendParameter))
                {
                    if (layerRec != null)
                    {
                        RegisterLayerParam(bt.blendParameter, "BlendTree", ParameterOriginFlags.AnimatorBlendTree, layerRec, maContextTransform, maRemapByTransform, result);
                    }
                    if (mergeBtRef != null)
                    {
                        string p = ResolveMaParameterName(maContextTransform, bt.blendParameter, maRemapByTransform);
                        mergeBtRef.ReferencedParameters.Add(p);
                        GetOrCreateParam(result, p).Origins |= ParameterOriginFlags.MaMergeBlendTree;
                    }
                }

                if (bt.blendType != BlendTreeType.Simple1D && !string.IsNullOrEmpty(bt.blendParameterY))
                {
                    if (layerRec != null)
                    {
                        RegisterLayerParam(bt.blendParameterY, "BlendTree", ParameterOriginFlags.AnimatorBlendTree, layerRec, maContextTransform, maRemapByTransform, result);
                    }
                    if (mergeBtRef != null)
                    {
                        string p = ResolveMaParameterName(maContextTransform, bt.blendParameterY, maRemapByTransform);
                        mergeBtRef.ReferencedParameters.Add(p);
                        GetOrCreateParam(result, p).Origins |= ParameterOriginFlags.MaMergeBlendTree;
                    }
                }

                foreach (var child in children)
                {
                    if (child.motion is BlendTree childBt)
                    {
                        WalkBlendTree(childBt, layerRec, mergeBtRef, maContextTransform, maRemapByTransform, visitedBT, false, result);
                    }
                }
            }
        }

        private static void CollectNestedBlendTreeParams(
            BlendTree bt,
            Transform maContextTransform,
            Dictionary<Transform, Dictionary<string, string>> maRemapByTransform,
            HashSet<BlendTree> visited,
            HashSet<string> outParams)
        {
            if (bt == null || !visited.Add(bt)) return;

            if (bt.blendType == BlendTreeType.Direct)
            {
                foreach (var c in bt.children)
                {
                    if (!string.IsNullOrEmpty(c.directBlendParameter))
                    {
                        outParams.Add(ResolveMaParameterName(maContextTransform, c.directBlendParameter, maRemapByTransform));
                    }
                    if (c.motion is BlendTree childBt)
                    {
                        CollectNestedBlendTreeParams(childBt, maContextTransform, maRemapByTransform, visited, outParams);
                    }
                }
            }
            else
            {
                if (!string.IsNullOrEmpty(bt.blendParameter))
                {
                    outParams.Add(ResolveMaParameterName(maContextTransform, bt.blendParameter, maRemapByTransform));
                }
                if (bt.blendType != BlendTreeType.Simple1D && !string.IsNullOrEmpty(bt.blendParameterY))
                {
                    outParams.Add(ResolveMaParameterName(maContextTransform, bt.blendParameterY, maRemapByTransform));
                }
                foreach (var c in bt.children)
                {
                    if (c.motion is BlendTree childBt)
                    {
                        CollectNestedBlendTreeParams(childBt, maContextTransform, maRemapByTransform, visited, outParams);
                    }
                }
            }
        }

        private static void CollectAndAnalyzeMergeBlendTrees(
            GameObject avatarRoot,
            Dictionary<Transform, Dictionary<string, string>> maRemapByTransform,
            AvatarAnalysisResult result)
        {
#if AVCLEANER_MODULAR_AVATAR
            foreach (var mbt in avatarRoot.GetComponentsInChildren<ModularAvatarMergeBlendTree>(true))
            {
                if (mbt == null || !mbt.gameObject.activeInHierarchy || !mbt.enabled) continue;
                if (!(mbt.Motion is BlendTree rootBt)) continue;

                var mbtRef = new MergeBlendTreeRef
                {
                    SourceObject = mbt.gameObject,
                    Component = mbt,
                    RootBlendTree = rootBt
                };

                WalkBlendTree(rootBt, null, mbtRef, mbt.transform, maRemapByTransform, new HashSet<BlendTree>(), true, result);
                result.MergeBlendTrees.Add(mbtRef);

                foreach (var paramName in mbtRef.ReferencedParameters)
                {
                    var rec = GetOrCreateParam(result, paramName);
                    if (!rec.MergeBlendTreeUsages.Contains(mbtRef))
                    {
                        rec.MergeBlendTreeUsages.Add(mbtRef);
                    }
                }
            }
#endif
        }

        private static void ApplyBuiltInAndDynamicsFlags(
            List<(string prefix, ParameterOriginFlags flag, string[] suffixes, string sourceLabel)> prefixes,
            Dictionary<string, (ParameterOriginFlags flag, List<string> sources)> exacts,
            AvatarAnalysisResult result)
        {
            foreach (var kvp in result.Parameters)
            {
                var rec = kvp.Value;
                if (VrcBuiltInParameters.Contains(rec.Name))
                {
                    rec.Origins |= ParameterOriginFlags.VrcBuiltIn;
                }

                if (exacts.TryGetValue(rec.Name, out var exact))
                {
                    rec.Origins |= exact.flag;
                    foreach (var s in exact.sources)
                    {
                        if (!rec.DynamicsSources.Contains(s)) rec.DynamicsSources.Add(s);
                    }
                }

                foreach (var p in prefixes)
                {
                    if (string.Equals(rec.Name, p.prefix, StringComparison.Ordinal))
                    {
                        rec.Origins |= p.flag;
                        if (!rec.DynamicsSources.Contains(p.sourceLabel)) rec.DynamicsSources.Add(p.sourceLabel);
                        continue;
                    }

                    foreach (var suffix in p.suffixes)
                    {
                        if (string.Equals(rec.Name, p.prefix + suffix, StringComparison.Ordinal))
                        {
                            rec.Origins |= p.flag;
                            if (!rec.DynamicsSources.Contains(p.sourceLabel)) rec.DynamicsSources.Add(p.sourceLabel);
                            break;
                        }
                    }
                }
            }
        }

        private static void FinalizeCrossReferencesAndClassification(AvatarAnalysisResult result)
        {
            // Link Menus -> Layers via shared parameters
            foreach (var layer in result.AllLayers)
            {
                foreach (var paramName in layer.ReferencedParameters)
                {
                    if (result.Parameters.TryGetValue(paramName, out var rec))
                    {
                        foreach (var menuId in rec.UsedByMenuIds)
                        {
                            layer.LinkedMenuIds.Add(menuId);
                        }
                    }
                }
            }

            // Fixed-point propagation of active/reachable parameters
            // Seed: BuiltIn, PhysBone/Contact/Raycast, MenuControl
            var activeParams = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rec in result.Parameters.Values)
            {
                if (rec.IsBuiltIn || rec.IsDynamics || rec.UsedByMenuIds.Count > 0)
                {
                    activeParams.Add(rec.Name);
                }
            }

            bool changed = true;
            while (changed)
            {
                changed = false;
                foreach (var layer in result.AllLayers)
                {
                    if (layer.DrivenParameters.Count == 0) continue;

                    // A layer can fire its ParameterDrivers if it has no parameter conditions OR at least one referenced param is active
                    bool layerCanRun = layer.ReferencedParameters.Count == 0 ||
                                       layer.ReferencedParameters.Any(p => activeParams.Contains(p));
                    if (!layerCanRun) continue;

                    foreach (var driven in layer.DrivenParameters)
                    {
                        if (activeParams.Add(driven))
                        {
                            changed = true;
                        }
                    }
                }
            }

            // Classify each Parameter
            int totalSyncedBits = 0;
            int unusedParamCount = 0;

            foreach (var rec in result.Parameters.Values)
            {
                totalSyncedBits += rec.EffectiveSyncedBitCost;

                bool usedInAnimator = rec.LayerUsages.Count > 0 || rec.MergeBlendTreeUsages.Count > 0;
                bool usedInMenu = rec.UsedByMenuIds.Count > 0;
                bool isActive = activeParams.Contains(rec.Name);

                if (rec.IsBuiltIn || rec.IsDynamics)
                {
                    rec.UnusedKind = UnusedParameterKind.None;
                }
                else if (!usedInMenu && !usedInAnimator)
                {
                    // Defined in ExpressionParameters / MA Parameters / AnimatorController params, but referenced NOWHERE
                    rec.UnusedKind = UnusedParameterKind.CompletelyOrphan;
                    unusedParamCount++;
                }
                else if (!usedInAnimator && (rec.InVrcExpressionParams || rec.MaEntries.Count > 0))
                {
                    // In Menu or ExpressionParameters, but NO Animator layer or MergeBlendTree actually uses it!
                    // (Wait: if a menu toggles it, it might be an external OSC / unused menu param — mark only if not used in menu either, OR mark as ParamsOnlyNotInAnimator!)
                    if (!usedInMenu)
                    {
                        rec.UnusedKind = UnusedParameterKind.ParamsOnlyNotInAnimator;
                        unusedParamCount++;
                    }
                }
                else if (!isActive && usedInAnimator)
                {
                    // Used inside Animator, but NOTHING drives it (no Menu, BuiltIn, Dynamics, or active Driver)
                    rec.UnusedKind = UnusedParameterKind.AnimatorOnlyNoDriver;
                    unusedParamCount++;
                }
                else
                {
                    rec.UnusedKind = UnusedParameterKind.None;
                }
            }

            // Classify each Layer
            int unusedLayerCount = 0;
            foreach (var layer in result.AllLayers)
            {
                if (layer.StateCount == 0)
                {
                    layer.Category = LayerCategory.EmptyLayer;
                    unusedLayerCount++;
                }
                else if (layer.ReferencedParameters.Count == 0)
                {
                    layer.Category = LayerCategory.ConstantNoParameter;
                }
                else if (layer.LinkedMenuIds.Count > 0)
                {
                    layer.Category = LayerCategory.MenuControlled;
                }
                else
                {
                    bool hasBuiltInOrDynamics = layer.ReferencedParameters.Any(p =>
                        result.Parameters.TryGetValue(p, out var pr) && pr.IsExternalProtected);
                    bool hasActiveDriver = layer.ReferencedParameters.Any(p => activeParams.Contains(p));

                    if (hasBuiltInOrDynamics)
                    {
                        layer.Category = LayerCategory.BuiltInOrDynamics;
                    }
                    else if (hasActiveDriver)
                    {
                        layer.Category = LayerCategory.DriverControlled;
                    }
                    else
                    {
                        layer.Category = LayerCategory.UnusedNoSource;
                        unusedLayerCount++;
                    }
                }
            }

            result.ParameterList = result.Parameters.Values
                .OrderByDescending(p => p.EffectiveSyncedBitCost)
                .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            result.CurrentSyncedBits = totalSyncedBits;
            result.UnusedParameterCount = unusedParamCount;
            result.UnusedLayerCount = unusedLayerCount;
        }

        // =========================================================================
        // AnimationClip Impact Analysis (What does each layer / DBT branch animate?)
        // =========================================================================
        private class ParsedClipData
        {
            public List<string> ToggledPaths = new List<string>();
            public Dictionary<string, HashSet<string>> BlendShapesByPath = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            public List<string> MaterialSwapPaths = new List<string>();
            public Dictionary<string, HashSet<string>> ShaderPropsByPath = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            public Dictionary<string, HashSet<string>> OtherPropsByPath = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        }

        private static void PopulateAnimationImpacts(VRCAvatarDescriptor descriptor, AvatarAnalysisResult result)
        {
            var clipCache = new Dictionary<AnimationClip, ParsedClipData>();

            foreach (var ctrl in result.Controllers)
            {
                if (ctrl.Controller == null) continue;
                string basePath = GetControllerRelativeBasePath(descriptor, ctrl);
                var acLayers = ctrl.Controller.layers;

                foreach (var layerRec in ctrl.Layers)
                {
                    if (layerRec.LayerIndex < 0 || layerRec.LayerIndex >= acLayers.Length) continue;
                    var sm = acLayers[layerRec.LayerIndex].stateMachine;
                    if (sm == null) continue;

                    var clips = new List<AnimationClip>();
                    var clipSet = new HashSet<AnimationClip>();
                    CollectClipsInStateMachine(sm, new HashSet<AnimatorStateMachine>(), new HashSet<BlendTree>(), clipSet, clips);
                    FillImpactFromClips(layerRec.Impact, clips, basePath, clipCache);

                    foreach (var br in layerRec.DirectBlendTreeBranches)
                    {
                        var brClips = new List<AnimationClip>();
                        var brClipSet = new HashSet<AnimationClip>();
                        CollectClipsInMotion(br.ChildMotion, new HashSet<BlendTree>(), brClipSet, brClips);
                        FillImpactFromClips(br.Impact, brClips, basePath, clipCache);
                    }
                }
            }

            foreach (var mbt in result.MergeBlendTrees)
            {
                string basePath = GetMergeBlendTreeRelativeBasePath(descriptor, mbt);
                foreach (var br in mbt.DirectBranches)
                {
                    var brClips = new List<AnimationClip>();
                    var brClipSet = new HashSet<AnimationClip>();
                    CollectClipsInMotion(br.ChildMotion, new HashSet<BlendTree>(), brClipSet, brClips);
                    FillImpactFromClips(br.Impact, brClips, basePath, clipCache);
                }
            }
        }

        private static string GetControllerRelativeBasePath(VRCAvatarDescriptor descriptor, ControllerSourceInfo ctrl)
        {
#if AVCLEANER_MODULAR_AVATAR
            if (ctrl.IsModularAvatar && ctrl.MaMergeAnimator != null &&
                ctrl.MaMergeAnimator.pathMode == MergeAnimatorPathMode.Relative)
            {
                Transform baseTransform = ctrl.MaMergeAnimator.transform;
                var rootRef = ctrl.MaMergeAnimator.relativePathRoot?.Get(ctrl.MaMergeAnimator);
                if (rootRef != null) baseTransform = rootRef.transform;
                return AnimationUtility.CalculateTransformPath(baseTransform, descriptor.transform);
            }
#endif
            return string.Empty;
        }

        private static string GetMergeBlendTreeRelativeBasePath(VRCAvatarDescriptor descriptor, MergeBlendTreeRef mbt)
        {
#if AVCLEANER_MODULAR_AVATAR
            if (mbt.Component != null && mbt.Component.PathMode == MergeAnimatorPathMode.Relative)
            {
                Transform baseTransform = mbt.Component.transform;
                var rootRef = mbt.Component.RelativePathRoot?.Get(mbt.Component);
                if (rootRef != null) baseTransform = rootRef.transform;
                return AnimationUtility.CalculateTransformPath(baseTransform, descriptor.transform);
            }
#endif
            return string.Empty;
        }

        private static string CombineHierarchyPath(string basePath, string relPath)
        {
            if (string.IsNullOrEmpty(basePath)) return relPath ?? string.Empty;
            if (string.IsNullOrEmpty(relPath)) return basePath;
            return basePath + "/" + relPath;
        }

        private static void CollectClipsInStateMachine(
            AnimatorStateMachine sm,
            HashSet<AnimatorStateMachine> visitedSm,
            HashSet<BlendTree> visitedBt,
            HashSet<AnimationClip> clipSet,
            List<AnimationClip> outClips)
        {
            if (sm == null || !visitedSm.Add(sm)) return;

            if (sm.states != null)
            {
                foreach (var cs in sm.states)
                {
                    if (cs.state != null && cs.state.motion != null)
                    {
                        CollectClipsInMotion(cs.state.motion, visitedBt, clipSet, outClips);
                    }
                }
            }

            if (sm.stateMachines != null)
            {
                foreach (var csm in sm.stateMachines)
                {
                    CollectClipsInStateMachine(csm.stateMachine, visitedSm, visitedBt, clipSet, outClips);
                }
            }
        }

        private static void CollectClipsInMotion(
            Motion motion,
            HashSet<BlendTree> visitedBt,
            HashSet<AnimationClip> clipSet,
            List<AnimationClip> outClips)
        {
            if (motion == null) return;
            if (motion is AnimationClip clip)
            {
                if (clipSet.Add(clip)) outClips.Add(clip);
            }
            else if (motion is BlendTree bt && visitedBt.Add(bt))
            {
                foreach (var child in bt.children)
                {
                    CollectClipsInMotion(child.motion, visitedBt, clipSet, outClips);
                }
            }
        }

        private static ParsedClipData ParseClip(AnimationClip clip, Dictionary<AnimationClip, ParsedClipData> cache)
        {
            if (cache.TryGetValue(clip, out var cached)) return cached;

            var data = new ParsedClipData();
            var toggledSet = new HashSet<string>(StringComparer.Ordinal);
            var matSwapSet = new HashSet<string>(StringComparer.Ordinal);

            var curveBindings = AnimationUtility.GetCurveBindings(clip);
            foreach (var b in curveBindings)
            {
                string path = b.path ?? string.Empty;
                string prop = b.propertyName ?? string.Empty;

                if (b.type == typeof(GameObject) && prop == "m_IsActive")
                {
                    if (toggledSet.Add(path)) data.ToggledPaths.Add(path);
                }
                else if (prop.StartsWith("blendShape.", StringComparison.Ordinal))
                {
                    string shapeName = prop.Substring("blendShape.".Length);
                    if (!data.BlendShapesByPath.TryGetValue(path, out var set))
                    {
                        set = new HashSet<string>(StringComparer.Ordinal);
                        data.BlendShapesByPath[path] = set;
                    }
                    set.Add(shapeName);
                }
                else if (prop.StartsWith("material.", StringComparison.Ordinal))
                {
                    string matProp = prop.Substring("material.".Length);
                    int dot = matProp.IndexOf('.');
                    if (dot > 0) matProp = matProp.Substring(0, dot); // collapse _Color.r/.g/.b/.a -> _Color
                    if (!data.ShaderPropsByPath.TryGetValue(path, out var set))
                    {
                        set = new HashSet<string>(StringComparer.Ordinal);
                        data.ShaderPropsByPath[path] = set;
                    }
                    set.Add(matProp);
                }
                else
                {
                    string typeName = b.type != null ? b.type.Name : "Prop";
                    string shortProp = prop;
                    if (typeName == "Animator" && string.IsNullOrEmpty(path))
                    {
                        // Humanoid muscle or Animator parameter curve
                        shortProp = prop;
                    }
                    else if (shortProp.StartsWith("m_LocalPosition", StringComparison.Ordinal)) shortProp = "Position";
                    else if (shortProp.StartsWith("m_LocalRotation", StringComparison.Ordinal) || shortProp.StartsWith("localEulerAngles", StringComparison.Ordinal)) shortProp = "Rotation";
                    else if (shortProp.StartsWith("m_LocalScale", StringComparison.Ordinal)) shortProp = "Scale";
                    else if (shortProp == "m_Enabled") shortProp = $"{typeName}.Enabled";
                    else shortProp = $"{typeName}.{shortProp}";

                    if (!data.OtherPropsByPath.TryGetValue(path, out var set))
                    {
                        set = new HashSet<string>(StringComparer.Ordinal);
                        data.OtherPropsByPath[path] = set;
                    }
                    set.Add(shortProp);
                }
            }

            var objBindings = AnimationUtility.GetObjectReferenceCurveBindings(clip);
            foreach (var b in objBindings)
            {
                string path = b.path ?? string.Empty;
                string prop = b.propertyName ?? string.Empty;
                if (prop.StartsWith("m_Materials", StringComparison.Ordinal))
                {
                    if (matSwapSet.Add(path)) data.MaterialSwapPaths.Add(path);
                }
                else
                {
                    string typeName = b.type != null ? b.type.Name : "Obj";
                    if (!data.OtherPropsByPath.TryGetValue(path, out var set))
                    {
                        set = new HashSet<string>(StringComparer.Ordinal);
                        data.OtherPropsByPath[path] = set;
                    }
                    set.Add($"{typeName}.{prop}");
                }
            }

            cache[clip] = data;
            return data;
        }

        private static void FillImpactFromClips(
            LayerAnimationImpact impact,
            List<AnimationClip> clips,
            string basePath,
            Dictionary<AnimationClip, ParsedClipData> clipCache)
        {
            var toggledSet = new HashSet<string>(impact.ToggledObjectPaths, StringComparer.Ordinal);
            var matSwapSet = new HashSet<string>(impact.MaterialSwapPaths, StringComparer.Ordinal);
            var blendByPath = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var shaderByPath = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var otherByPath = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

            foreach (var clip in clips)
            {
                if (clip == null) continue;
                if (!impact.Clips.Contains(clip)) impact.Clips.Add(clip);

                var parsed = ParseClip(clip, clipCache);

                foreach (var p in parsed.ToggledPaths)
                {
                    string full = CombineHierarchyPath(basePath, p);
                    if (toggledSet.Add(full)) impact.ToggledObjectPaths.Add(full);
                }
                foreach (var p in parsed.MaterialSwapPaths)
                {
                    string full = CombineHierarchyPath(basePath, p);
                    if (matSwapSet.Add(full)) impact.MaterialSwapPaths.Add(full);
                }
                foreach (var kvp in parsed.BlendShapesByPath)
                {
                    string full = CombineHierarchyPath(basePath, kvp.Key);
                    if (!blendByPath.TryGetValue(full, out var set))
                    {
                        set = new HashSet<string>(StringComparer.Ordinal);
                        blendByPath[full] = set;
                    }
                    foreach (var s in kvp.Value) set.Add(s);
                }
                foreach (var kvp in parsed.ShaderPropsByPath)
                {
                    string full = CombineHierarchyPath(basePath, kvp.Key);
                    if (!shaderByPath.TryGetValue(full, out var set))
                    {
                        set = new HashSet<string>(StringComparer.Ordinal);
                        shaderByPath[full] = set;
                    }
                    foreach (var s in kvp.Value) set.Add(s);
                }
                foreach (var kvp in parsed.OtherPropsByPath)
                {
                    string full = CombineHierarchyPath(basePath, kvp.Key);
                    if (!otherByPath.TryGetValue(full, out var set))
                    {
                        set = new HashSet<string>(StringComparer.Ordinal);
                        otherByPath[full] = set;
                    }
                    foreach (var s in kvp.Value) set.Add(s);
                }
            }

            foreach (var kvp in blendByPath.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                var list = kvp.Value.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
                string shown = string.Join(", ", list.Take(5)) + (list.Count > 5 ? $" (+{list.Count - 5})" : "");
                impact.BlendShapeSummaries.Add($"{LayerAnimationImpact.GetLeafName(kvp.Key)}: {shown}");
            }
            foreach (var kvp in shaderByPath.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                var list = kvp.Value.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
                string shown = string.Join(", ", list.Take(4)) + (list.Count > 4 ? $" (+{list.Count - 4})" : "");
                impact.ShaderPropertySummaries.Add($"{LayerAnimationImpact.GetLeafName(kvp.Key)}: {shown}");
            }
            foreach (var kvp in otherByPath.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                var list = kvp.Value.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
                string shown = string.Join(", ", list.Take(4)) + (list.Count > 4 ? $" (+{list.Count - 4})" : "");
                impact.OtherAnimatedSummaries.Add($"{LayerAnimationImpact.GetLeafName(kvp.Key)}: {shown}");
            }
        }

        private static void AddUnique(List<string> list, string item)
        {
            if (!string.IsNullOrEmpty(item) && !list.Contains(item))
            {
                list.Add(item);
            }
        }
    }
}
