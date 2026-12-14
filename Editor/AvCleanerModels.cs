using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Avatars.ScriptableObjects;
#if AVCLEANER_MODULAR_AVATAR
using nadena.dev.modular_avatar.core;
#endif

namespace AvCleaner.Editor
{
    public enum MenuNodeSourceKind
    {
        VrcRootMenu,
        VrcControl,
        MaMenuInstaller,
        MaMenuItem,
        MaMenuGroup
    }

    [Flags]
    public enum ParameterOriginFlags
    {
        None = 0,
        VrcBuiltIn = 1 << 0,
        ExpressionParam = 1 << 1,
        MaParameter = 1 << 2,
        AnimatorParam = 1 << 3,
        PhysBone = 1 << 4,
        ContactReceiver = 1 << 5,
        VrcRaycast = 1 << 6,
        MenuControl = 1 << 7,
        ParameterDriverWrite = 1 << 8,
        ParameterDriverRead = 1 << 9,
        AnimatorTransition = 1 << 10,
        AnimatorBlendTree = 1 << 11,
        AnimatorStateParam = 1 << 12,
        MaMergeBlendTree = 1 << 13
    }

    public enum UnusedParameterKind
    {
        None,
        CompletelyOrphan,       // ExpressionParam or AnimatorParam with no menu & no animator usage
        ParamsOnlyNotInAnimator,// Defined in ExpressionParameters / MA Parameters, never referenced by any Animator
        AnimatorOnlyNoDriver    // Used in Animator, never driven by Menu / BuiltIn / PhysBone / Contact / Active Driver
    }

    public enum LayerCategory
    {
        MenuControlled,
        BuiltInOrDynamics,
        ConstantNoParameter,
        DriverControlled,
        UnusedNoSource,
        EmptyLayer
    }

    public enum LayerDeleteSafety
    {
        Safe,       // Single/deleted menu param only, no special side-effects
        Review,     // Has ParameterDriver / TrackingControl / PlayAudio / multiple clips or non-toggle effects
        Caution     // Targeted by LayerControl, Layer 0, or constant/builtin override
    }

    public class LayerAnimationImpact
    {
        public List<AnimationClip> Clips = new List<AnimationClip>();
        public List<string> ToggledObjectPaths = new List<string>();       // m_IsActive targets
        public List<string> BlendShapeSummaries = new List<string>();      // "Body: Shrink_Jacket"
        public List<string> MaterialSwapPaths = new List<string>();        // m_Materials object-ref targets
        public List<string> ShaderPropertySummaries = new List<string>();  // "Jacket: _Color, _HueShift"
        public List<string> OtherAnimatedSummaries = new List<string>();   // Transform / PhysBone / Component enabled, etc.
        public List<string> SpecialBehaviours = new List<string>();        // ParameterDriver / LayerControl / TrackingControl / PlayAudio

        public bool HasAnyEffect =>
            Clips.Count > 0 ||
            ToggledObjectPaths.Count > 0 ||
            BlendShapeSummaries.Count > 0 ||
            MaterialSwapPaths.Count > 0 ||
            ShaderPropertySummaries.Count > 0 ||
            OtherAnimatedSummaries.Count > 0 ||
            SpecialBehaviours.Count > 0;

        public string BuildOneLineSummary()
        {
            var parts = new List<string>();
            if (ToggledObjectPaths.Count > 0)
            {
                var names = ToggledObjectPaths.Select(GetLeafName).Distinct().Take(3);
                parts.Add($"表示切替: {string.Join(", ", names)}" + (ToggledObjectPaths.Count > 3 ? $" (+{ToggledObjectPaths.Count - 3})" : ""));
            }
            if (BlendShapeSummaries.Count > 0)
            {
                parts.Add($"BlendShape: {BlendShapeSummaries.Count}件");
            }
            if (MaterialSwapPaths.Count > 0)
            {
                parts.Add($"Material切替: {MaterialSwapPaths.Count}件");
            }
            if (ShaderPropertySummaries.Count > 0)
            {
                parts.Add($"Shader値: {ShaderPropertySummaries.Count}件");
            }
            if (OtherAnimatedSummaries.Count > 0)
            {
                parts.Add($"その他制御: {OtherAnimatedSummaries.Count}件");
            }
            if (SpecialBehaviours.Count > 0)
            {
                parts.Add($"VRC制御: {SpecialBehaviours.Count}件");
            }
            if (parts.Count == 0)
            {
                return Clips.Count > 0 ? $"Clip {Clips.Count}個 (空/プロパティなし)" : "操作対象なし (空ステート)";
            }
            return string.Join(" / ", parts);
        }

        public static string GetLeafName(string hierarchyPath)
        {
            if (string.IsNullOrEmpty(hierarchyPath)) return "(Avatar Root)";
            int idx = hierarchyPath.LastIndexOf('/');
            return idx >= 0 && idx + 1 < hierarchyPath.Length ? hierarchyPath.Substring(idx + 1) : hierarchyPath;
        }
    }

    public enum ApplyMode
    {
        CloneAssetsSafe,
        DirectEdit
    }

    public class AvCleanerOptions
    {
        public ApplyMode ApplyMode = ApplyMode.CloneAssetsSafe;
        public string OutputBaseFolder = "Assets/AvCleaner_Output";
        public bool AutoPruneEmptySubMenus = true;
        public bool RemapLayerControlIndices = true;
        public bool DuplicateAvatarInScene = false;
        public bool DestroyMaMenuItemComponent = true; // false = disable only
        public bool RemoveEmptyMaMergeAnimator = true;
    }

    public class MenuParamBinding
    {
        public string ParameterName;
        public string Role; // "Main", "Sub0", "Sub1", etc.
        public float Value;
    }

    public class MenuItemNode
    {
        public string Id;
        public string Name;
        public MenuNodeSourceKind SourceKind;
        public VRCExpressionsMenu.Control.ControlType ControlType;
        public Texture2D Icon;

        // VRC Menu source info
        public VRCExpressionsMenu SourceMenuAsset;
        public int ControlIndex = -1;
        public VRCExpressionsMenu TargetSubMenuAsset;

        // Modular Avatar source info
        public GameObject SourceGameObject;
#if AVCLEANER_MODULAR_AVATAR
        public ModularAvatarMenuInstaller MaInstaller;
        public ModularAvatarMenuItem MaMenuItem;
        public ModularAvatarMenuGroup MaMenuGroup;
#endif
        public bool HasMaReactiveComponents;
        public List<string> MaReactiveComponentNames = new List<string>();

        // Hierarchy
        public MenuItemNode Parent;
        public List<MenuItemNode> Children = new List<MenuItemNode>();

        // Parameters directly touched by this menu item
        public List<MenuParamBinding> ParamBindings = new List<MenuParamBinding>();
        public HashSet<string> DirectParameters = new HashSet<string>(StringComparer.Ordinal);

        // UI & Selection state
        public bool MarkedForDeletion;
        public bool IsExpanded = true;

        public bool IsModularAvatar =>
            SourceKind == MenuNodeSourceKind.MaMenuInstaller ||
            SourceKind == MenuNodeSourceKind.MaMenuItem ||
            SourceKind == MenuNodeSourceKind.MaMenuGroup;

        public bool IsVirtualContainer => SourceKind == MenuNodeSourceKind.VrcRootMenu;

        public IEnumerable<MenuItemNode> EnumerateSelfAndDescendants()
        {
            yield return this;
            foreach (var child in Children)
            {
                foreach (var desc in child.EnumerateSelfAndDescendants())
                {
                    yield return desc;
                }
            }
        }

        public bool HasAnyDescendantMarked()
        {
            foreach (var child in Children)
            {
                if (child.MarkedForDeletion || child.HasAnyDescendantMarked())
                {
                    return true;
                }
            }
            return false;
        }

        public bool AreAllChildrenMarked()
        {
            if (Children.Count == 0) return MarkedForDeletion;
            foreach (var child in Children)
            {
                if (!child.MarkedForDeletion) return false;
            }
            return true;
        }

        public void SetMarkedRecursive(bool marked)
        {
            if (!IsVirtualContainer)
            {
                MarkedForDeletion = marked;
            }
            foreach (var child in Children)
            {
                child.SetMarkedRecursive(marked);
            }
        }

        public HashSet<string> CollectSubtreeParameters()
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (var node in EnumerateSelfAndDescendants())
            {
                foreach (var p in node.DirectParameters)
                {
                    set.Add(p);
                }
            }
            return set;
        }
    }

    public class MaParameterEntryRef
    {
        public GameObject SourceObject;
#if AVCLEANER_MODULAR_AVATAR
        public ModularAvatarParameters Component;
        public ParameterConfig Config;
#endif
        public int EntryIndex;
        public string EffectiveName;
        public bool IsSynced;
        public int BitCost;
    }

    public class ControllerParameterRef
    {
        public ControllerSourceInfo ControllerInfo;
        public string ParameterName;
        public AnimatorControllerParameterType ParameterType;
    }

    public class ParameterUsageInLayer
    {
        public AnimatorLayerRecord Layer;
        public List<string> UsageKinds = new List<string>(); // e.g. "Transition", "BlendTree", "DirectBT", "Driver(Write)", "Driver(Read)", "StateParam"
    }

    public class MergeBlendTreeRef
    {
        public GameObject SourceObject;
#if AVCLEANER_MODULAR_AVATAR
        public ModularAvatarMergeBlendTree Component;
#endif
        public BlendTree RootBlendTree;
        public HashSet<string> ReferencedParameters = new HashSet<string>(StringComparer.Ordinal);
        public List<DirectBlendTreeBranchInfo> DirectBranches = new List<DirectBlendTreeBranchInfo>();
    }

    public class ParameterRecord
    {
        public string Name;
        public ParameterOriginFlags Origins;

        // VRCExpressionParameters details
        public bool InVrcExpressionParams;
        public int VrcExpressionParamIndex = -1;
        public VRCExpressionParameters.ValueType ValueType;
        public bool NetworkSynced;
        public bool Saved;
        public float DefaultValue;
        public int BitCost;

        // MA Parameters details
        public List<MaParameterEntryRef> MaEntries = new List<MaParameterEntryRef>();

        // Animator Controllers defining this parameter
        public List<ControllerParameterRef> AnimatorDefinitions = new List<ControllerParameterRef>();

        // Cross-references
        public HashSet<string> UsedByMenuIds = new HashSet<string>(StringComparer.Ordinal);
        public List<ParameterUsageInLayer> LayerUsages = new List<ParameterUsageInLayer>();
        public List<MergeBlendTreeRef> MergeBlendTreeUsages = new List<MergeBlendTreeRef>();

        // ParameterDriver relationships
        public HashSet<string> DrivenByLayerIds = new HashSet<string>(StringComparer.Ordinal);
        public HashSet<string> ReadByDriverInLayerIds = new HashSet<string>(StringComparer.Ordinal);

        // Dynamics details
        public List<string> DynamicsSources = new List<string>();

        // Classification
        public UnusedParameterKind UnusedKind = UnusedParameterKind.None;

        // User manual toggle (for unused parameters)
        public bool ManualDeleteUnused;

        public bool IsBuiltIn => (Origins & ParameterOriginFlags.VrcBuiltIn) != 0;
        public bool IsDynamics => (Origins & (ParameterOriginFlags.PhysBone | ParameterOriginFlags.ContactReceiver | ParameterOriginFlags.VrcRaycast)) != 0;
        public bool IsExternalProtected => IsBuiltIn || IsDynamics;

        public int EffectiveSyncedBitCost
        {
            get
            {
                if (InVrcExpressionParams)
                {
                    return NetworkSynced ? BitCost : 0;
                }
                int maxMaCost = 0;
                foreach (var entry in MaEntries)
                {
                    if (entry.IsSynced && entry.BitCost > maxMaCost)
                    {
                        maxMaCost = entry.BitCost;
                    }
                }
                return maxMaCost;
            }
        }
    }

    public class ControllerSourceInfo
    {
        public string Id;
        public AnimatorController Controller;
        public string SourceLabel;
        public VRCAvatarDescriptor.AnimLayerType LayerType;
        public bool IsSpecialLayer;
        public int DescriptorLayerIndex = -1;
        public bool IsModularAvatar;
        public GameObject SourceGameObject;
#if AVCLEANER_MODULAR_AVATAR
        public ModularAvatarMergeAnimator MaMergeAnimator;
#endif
        public List<AnimatorLayerRecord> Layers = new List<AnimatorLayerRecord>();
    }

    public class DirectBlendTreeBranchInfo
    {
        public string Id;
        public BlendTree ParentBlendTree;
        public int ChildIndex;
        public string DirectBlendParameter;
        public Motion ChildMotion;
        public string ChildName;
        public HashSet<string> NestedParameters = new HashSet<string>(StringComparer.Ordinal);

        // Owner references
        public AnimatorLayerRecord OwnerLayer;
        public MergeBlendTreeRef OwnerMergeBlendTree;

        // Animation impact & manual protection
        public LayerAnimationImpact Impact = new LayerAnimationImpact();
        public bool ForceKeep;

        public HashSet<string> AllParameters
        {
            get
            {
                var set = new HashSet<string>(NestedParameters, StringComparer.Ordinal);
                if (!string.IsNullOrEmpty(DirectBlendParameter))
                {
                    set.Add(DirectBlendParameter);
                }
                return set;
            }
        }
    }

    public class AnimatorLayerRecord
    {
        public string Id;
        public ControllerSourceInfo ControllerInfo;
        public int LayerIndex;
        public string LayerName;
        public float DefaultWeight;
        public int StateCount;

        // Parameters read by transitions, blend trees, state params, or driver sources
        public HashSet<string> ReferencedParameters = new HashSet<string>(StringComparer.Ordinal);
        // Parameters written by VRCAvatarParameterDriver inside this layer
        public HashSet<string> DrivenParameters = new HashSet<string>(StringComparer.Ordinal);

        // Detailed usage map: paramName -> set of usage descriptions
        public Dictionary<string, HashSet<string>> ParameterUsageDetails = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        // Direct BlendTree support
        public List<DirectBlendTreeBranchInfo> DirectBlendTreeBranches = new List<DirectBlendTreeBranchInfo>();
        public bool IsSharedDirectBlendTreeLayer;

        // Linked Menus (resolved from ReferencedParameters)
        public HashSet<string> LinkedMenuIds = new HashSet<string>(StringComparer.Ordinal);

        // LayerControl incoming references (other layers targeting this layer index)
        public bool TargetedByLayerControl;

        // What this layer actually animates (AnimationClips, m_IsActive, BlendShapes, Materials, SMBs)
        public LayerAnimationImpact Impact = new LayerAnimationImpact();

        // Classification
        public LayerCategory Category;

        // User manual overrides
        public bool ManualDelete;
        public bool ForceKeep; // User explicitly chose to keep this layer even if its menu is deleted

        public void AddParamUsage(string paramName, string kind)
        {
            if (string.IsNullOrEmpty(paramName)) return;
            ReferencedParameters.Add(paramName);
            if (!ParameterUsageDetails.TryGetValue(paramName, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                ParameterUsageDetails[paramName] = set;
            }
            set.Add(kind);
        }
    }

    public class AvatarAnalysisResult
    {
        public VRCAvatarDescriptor AvatarDescriptor;
        public string AvatarName;
        public VRCExpressionsMenu RootMenuAsset;
        public VRCExpressionParameters ExpressionParametersAsset;

        public MenuItemNode MenuTreeRoot;
        public Dictionary<string, MenuItemNode> MenuNodesById = new Dictionary<string, MenuItemNode>(StringComparer.Ordinal);

        public Dictionary<string, ParameterRecord> Parameters = new Dictionary<string, ParameterRecord>(StringComparer.Ordinal);
        public List<ParameterRecord> ParameterList = new List<ParameterRecord>();

        public List<ControllerSourceInfo> Controllers = new List<ControllerSourceInfo>();
        public Dictionary<string, AnimatorLayerRecord> LayersById = new Dictionary<string, AnimatorLayerRecord>(StringComparer.Ordinal);
        public List<AnimatorLayerRecord> AllLayers = new List<AnimatorLayerRecord>();

        public List<MergeBlendTreeRef> MergeBlendTrees = new List<MergeBlendTreeRef>();

        // Summary metrics
        public int TotalMenuControlCount;
        public int CurrentSyncedBits;
        public int UnusedParameterCount;
        public int UnusedLayerCount;
        public List<string> Warnings = new List<string>();
    }

    public enum RemovalReason
    {
        MenuLinked,
        DriverChainLinked,
        UnusedManual,
        AutoPrunedEmptySubMenu
    }

    public class ParameterRemovalEntry
    {
        public ParameterRecord Parameter;
        public RemovalReason Reason;
        public string ReasonText;
    }

    public class SharedParameterNotice
    {
        public ParameterRecord Parameter;
        public List<string> DeletedMenuNames = new List<string>();
        public List<string> KeptByReasons = new List<string>();
    }

    public class LayerRemovalEntry
    {
        public AnimatorLayerRecord Layer;
        public RemovalReason Reason;
        public string ReasonText;
        public LayerDeleteSafety Safety = LayerDeleteSafety.Safe;
        public List<string> SafetyNotes = new List<string>();
    }

    public class DbtBranchRemovalEntry
    {
        public DirectBlendTreeBranchInfo Branch;
        public string ReasonText;
        public LayerDeleteSafety Safety = LayerDeleteSafety.Safe;
        public List<string> SafetyNotes = new List<string>();
    }

    public class SharedLayerNotice
    {
        public AnimatorLayerRecord Layer;
        public List<string> DeletedParameters = new List<string>();
        public List<string> KeptParameters = new List<string>();
    }

    public class DeletionPlan
    {
        public List<MenuItemNode> MenusToRemove = new List<MenuItemNode>();
        public List<MenuItemNode> AutoPrunedSubMenus = new List<MenuItemNode>();
        public HashSet<string> AllRemovedMenuIds = new HashSet<string>(StringComparer.Ordinal);

        public List<ParameterRemovalEntry> ParametersToRemove = new List<ParameterRemovalEntry>();
        public HashSet<string> RemovedParameterNames = new HashSet<string>(StringComparer.Ordinal);
        public List<SharedParameterNotice> ProtectedSharedParameters = new List<SharedParameterNotice>();

        public List<LayerRemovalEntry> LayersToRemove = new List<LayerRemovalEntry>();
        public HashSet<string> RemovedLayerIds = new HashSet<string>(StringComparer.Ordinal);
        public List<DbtBranchRemovalEntry> DbtBranchesToRemove = new List<DbtBranchRemovalEntry>();
        public List<SharedLayerNotice> SharedLayersKept = new List<SharedLayerNotice>();

        // Summary metrics
        public int CurrentSyncedBits;
        public int RemovedSyncedBits;
        public int AfterSyncedBits => Mathf.Max(0, CurrentSyncedBits - RemovedSyncedBits);

        public int RemovedVrcExpressionParamsCount;
        public int RemovedMaParamsCount;
        public int RemovedAnimatorParamsCount;
        public int AffectedControllersCount;
        public int AffectedVrcMenusCount;
        public int AffectedMaComponentsCount;

        public bool HasAnyWork =>
            MenusToRemove.Count > 0 ||
            AutoPrunedSubMenus.Count > 0 ||
            ParametersToRemove.Count > 0 ||
            LayersToRemove.Count > 0 ||
            DbtBranchesToRemove.Count > 0;
    }
}
