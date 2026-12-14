using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Avatars.ScriptableObjects;

namespace AvCleaner.Editor
{
    public class AvCleanerWindow : EditorWindow
    {
        private const int MaxVrcSyncedBits = 256;

        private VRCAvatarDescriptor _targetDescriptor;
        private AvatarAnalysisResult _analysis;
        private DeletionPlan _plan;
        private readonly AvCleanerOptions _options = new AvCleanerOptions();
        private AvCleanerApplyReport _lastReport;

        // UI State
        private int _activeTab;
        private readonly string[] _tabNames =
        {
            "メニュー別",
            "未使用アイテム",
            "パラメーター / Animator",
            "プレビュー ＆ 実行"
        };

        private MenuItemNode _selectedMenuNode;
        private string _menuSearch = string.Empty;
        private string _allSearch = string.Empty;
        private int _allSubTab; // 0 = Parameters, 1 = Animator Layers
        private int _paramFilterIndex; // 0=All, 1=Menu, 2=Unused, 3=BuiltIn/Dynamics, 4=ScheduledDelete
        private int _layerFilterIndex; // 0=All, 1=Menu, 2=Unused, 3=Protected, 4=ScheduledDelete

        // Scroll positions
        private Vector2 _menuTreeScroll;
        private Vector2 _menuDetailScroll;
        private Vector2 _unusedScroll;
        private Vector2 _allListScroll;
        private Vector2 _previewScroll;

        // Foldouts
        private bool _foldProtectedLayers = false;
        private bool _foldPreviewMenus = true;
        private bool _foldPreviewParams = true;
        private bool _foldPreviewProtectedParams = true;
        private bool _foldPreviewLayers = true;
        private bool _foldPreviewSharedLayers = true;

        // Cached GUIStyles
        private GUIStyle _badgeStyle;
        private GUIStyle _headerTitleStyle;
        private GUIStyle _sectionTitleStyle;
        private GUIStyle _richLabelStyle;
        private GUIStyle _dimLabelStyle;
        private GUIStyle _cardStyle;

        [MenuItem("Tools/AvCleaner - Avatar Menu & Animator Cleaner")]
        public static void OpenWindow()
        {
            var win = GetWindow<AvCleanerWindow>("AvCleaner");
            win.minSize = new Vector2(820, 560);
            win.Show();
        }

        [MenuItem("CONTEXT/VRCAvatarDescriptor/AvCleaner で解析...")]
        private static void OpenFromDescriptorContext(MenuCommand command)
        {
            var desc = command.context as VRCAvatarDescriptor;
            var win = GetWindow<AvCleanerWindow>("AvCleaner");
            win.minSize = new Vector2(820, 560);
            win.Show();
            if (desc != null)
            {
                win.SetAvatarAndAnalyze(desc);
            }
        }

        private void OnEnable()
        {
            if (_targetDescriptor == null)
            {
                TryAutoDetectSelectedAvatar();
            }
            else if (_analysis == null)
            {
                RunAnalysis();
            }
        }

        private void EnsureStyles()
        {
            if (_badgeStyle == null)
            {
                _badgeStyle = new GUIStyle(EditorStyles.miniLabel)
                {
                    alignment = TextAnchor.MiddleCenter,
                    fontStyle = FontStyle.Bold,
                    padding = new RectOffset(5, 5, 1, 1),
                    margin = new RectOffset(2, 2, 2, 2)
                };
            }
            if (_headerTitleStyle == null)
            {
                _headerTitleStyle = new GUIStyle(EditorStyles.boldLabel)
                {
                    fontSize = 14
                };
            }
            if (_sectionTitleStyle == null)
            {
                _sectionTitleStyle = new GUIStyle(EditorStyles.boldLabel)
                {
                    fontSize = 12
                };
            }
            if (_richLabelStyle == null)
            {
                _richLabelStyle = new GUIStyle(EditorStyles.label)
                {
                    richText = true,
                    wordWrap = true
                };
            }
            if (_dimLabelStyle == null)
            {
                _dimLabelStyle = new GUIStyle(EditorStyles.miniLabel)
                {
                    normal = { textColor = new Color(0.65f, 0.65f, 0.65f) }
                };
            }
            if (_cardStyle == null)
            {
                _cardStyle = new GUIStyle("HelpBox")
                {
                    padding = new RectOffset(10, 10, 8, 8)
                };
            }
        }

        public void SetAvatarAndAnalyze(VRCAvatarDescriptor desc)
        {
            _targetDescriptor = desc;
            _lastReport = null;
            RunAnalysis();
        }

        private void TryAutoDetectSelectedAvatar()
        {
            var go = Selection.activeGameObject;
            if (go == null) return;
            var desc = go.GetComponentInParent<VRCAvatarDescriptor>();
            if (desc == null) desc = go.GetComponentInChildren<VRCAvatarDescriptor>();
            if (desc != null)
            {
                SetAvatarAndAnalyze(desc);
            }
        }

        private void RunAnalysis()
        {
            _selectedMenuNode = null;
            if (_targetDescriptor == null)
            {
                _analysis = null;
                _plan = null;
                return;
            }

            _analysis = AvCleanerAnalyzer.Analyze(_targetDescriptor);
            RebuildPlan();
            Repaint();
        }

        private void RebuildPlan()
        {
            if (_analysis == null)
            {
                _plan = null;
                return;
            }
            _plan = AvCleanerPlanner.BuildPlan(_analysis, _options);
        }

        private void OnGUI()
        {
            EnsureStyles();

            DrawTopHeader();

            if (_targetDescriptor == null || _analysis == null)
            {
                DrawEmptyState();
                return;
            }

            DrawSummaryBar();
            DrawTabBar();

            EditorGUILayout.Space(4);

            switch (_activeTab)
            {
                case 0:
                    DrawMenuTreeTab();
                    break;
                case 1:
                    DrawUnusedTab();
                    break;
                case 2:
                    DrawAllInspectorTab();
                    break;
                case 3:
                    DrawPreviewAndApplyTab();
                    break;
            }
        }

        // =========================================================================
        // TOP HEADER & SUMMARY BAR
        // =========================================================================
        private void DrawTopHeader()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.BeginHorizontal();

            EditorGUILayout.LabelField("AvCleaner", _headerTitleStyle, GUILayout.Width(85));

            EditorGUI.BeginChangeCheck();
            var newDesc = (VRCAvatarDescriptor)EditorGUILayout.ObjectField(
                _targetDescriptor, typeof(VRCAvatarDescriptor), true);
            if (EditorGUI.EndChangeCheck())
            {
                SetAvatarAndAnalyze(newDesc);
            }

            if (GUILayout.Button("選択中から読込", GUILayout.Width(108)))
            {
                TryAutoDetectSelectedAvatar();
            }

            using (new EditorGUI.DisabledScope(_targetDescriptor == null))
            {
                if (GUILayout.Button("再解析", GUILayout.Width(64)))
                {
                    RunAnalysis();
                }
            }

            EditorGUILayout.EndHorizontal();

            // Warnings from analysis
            if (_analysis != null && _analysis.Warnings.Count > 0)
            {
                foreach (var w in _analysis.Warnings)
                {
                    EditorGUILayout.HelpBox(w, MessageType.Warning);
                }
            }

            EditorGUILayout.EndVertical();
        }

        private void DrawEmptyState()
        {
            GUILayout.FlexibleSpace();
            EditorGUILayout.BeginHorizontal();
            GUILayout.FlexibleSpace();
            EditorGUILayout.BeginVertical(_cardStyle, GUILayout.Width(480));
            EditorGUILayout.LabelField("VRChat アバターをセットしてください", _headerTitleStyle);
            EditorGUILayout.Space(4);
            EditorGUILayout.LabelField(
                "上の欄にシーン上のアバター（VRCAvatarDescriptor）をドラッグ＆ドロップするか、" +
                "Hierarchy でアバターを選択して「選択中から読込」をクリックしてください。\n\n" +
                "・VRC標準の ExpressionsMenu / ExpressionParameters / 各AnimatorController\n" +
                "・Modular Avatar (MA Menu Installer / Menu Item / Merge Animator / Parameters / Merge BlendTree)\n" +
                "をまとめて解析し、メニュー単位での連動削除と未使用アイテムの検出を行います。",
                _richLabelStyle);
            EditorGUILayout.Space(8);
            if (GUILayout.Button("選択中のアバターを読み込む", GUILayout.Height(28)))
            {
                TryAutoDetectSelectedAvatar();
            }
            EditorGUILayout.EndVertical();
            GUILayout.FlexibleSpace();
            EditorGUILayout.EndHorizontal();
            GUILayout.FlexibleSpace();
        }

        private void DrawSummaryBar()
        {
            if (_analysis == null || _plan == null) return;

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

            // Row 1: Synced Memory Bar
            EditorGUILayout.BeginHorizontal();
            string bitText = _plan.RemovedSyncedBits > 0
                ? $"Synced Memory: {_plan.CurrentSyncedBits} → {_plan.AfterSyncedBits} / {MaxVrcSyncedBits} bits  (-{_plan.RemovedSyncedBits} bits 削減)"
                : $"Synced Memory: {_plan.CurrentSyncedBits} / {MaxVrcSyncedBits} bits";

            EditorGUILayout.LabelField(bitText, EditorStyles.boldLabel, GUILayout.Width(390));

            Rect barRect = GUILayoutUtility.GetRect(120, 16, GUILayout.ExpandWidth(true));
            DrawSyncedBitsBar(barRect, _plan.CurrentSyncedBits, _plan.AfterSyncedBits);
            EditorGUILayout.EndHorizontal();

            // Row 2: Quick Counts & Direct Action Shortcut
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField(
                $"メニュー: {_analysis.TotalMenuControlCount}   |   パラメーター: {_analysis.ParameterList.Count}   |   " +
                $"Animatorレイヤー: {_analysis.AllLayers.Count} ({_analysis.Controllers.Count}個)   |   " +
                $"未使用検出: パラメーター {_analysis.UnusedParameterCount} / レイヤー {_analysis.UnusedLayerCount}",
                _dimLabelStyle);

            GUILayout.FlexibleSpace();

            if (_plan.HasAnyWork)
            {
                int delMenus = _plan.MenusToRemove.Count + _plan.AutoPrunedSubMenus.Count;
                var prevBg = GUI.backgroundColor;
                GUI.backgroundColor = new Color(0.95f, 0.45f, 0.4f);
                if (GUILayout.Button(
                    $"削除予定: Menu {delMenus} / Param {_plan.ParametersToRemove.Count} / Layer {_plan.LayersToRemove.Count}  → 確認・実行",
                    GUILayout.Height(20)))
                {
                    _activeTab = 3;
                }
                GUI.backgroundColor = prevBg;
            }
            else
            {
                EditorGUILayout.LabelField("削除選択なし", _dimLabelStyle, GUILayout.Width(80));
            }

            EditorGUILayout.EndHorizontal();
            EditorGUILayout.EndVertical();
        }

        private void DrawSyncedBitsBar(Rect rect, int beforeBits, int afterBits)
        {
            EditorGUI.DrawRect(rect, new Color(0.16f, 0.16f, 0.16f));

            float beforeRatio = Mathf.Clamp01(beforeBits / (float)MaxVrcSyncedBits);
            float afterRatio = Mathf.Clamp01(afterBits / (float)MaxVrcSyncedBits);

            // Removed portion preview (bright green)
            if (beforeBits > afterBits)
            {
                Rect removedRect = new Rect(
                    rect.x + rect.width * afterRatio,
                    rect.y + 1,
                    rect.width * (beforeRatio - afterRatio),
                    rect.height - 2);
                EditorGUI.DrawRect(removedRect, new Color(0.25f, 0.75f, 0.35f, 0.75f));
            }

            // Remaining portion
            Color fillColor = afterBits > MaxVrcSyncedBits
                ? new Color(0.9f, 0.25f, 0.25f)
                : (afterBits > 200 ? new Color(0.9f, 0.7f, 0.2f) : new Color(0.28f, 0.58f, 0.92f));
            Rect afterRect = new Rect(rect.x, rect.y + 1, rect.width * afterRatio, rect.height - 2);
            EditorGUI.DrawRect(afterRect, fillColor);

            // Border
            Handles.BeginGUI();
            Handles.color = new Color(0.35f, 0.35f, 0.35f);
            Handles.DrawWireCube(rect.center, rect.size);
            Handles.EndGUI();
        }

        private void DrawTabBar()
        {
            int unusedTotal = _analysis.UnusedParameterCount + _analysis.UnusedLayerCount;
            string[] dynamicTabs =
            {
                _tabNames[0],
                unusedTotal > 0 ? $"{_tabNames[1]} ({unusedTotal})" : _tabNames[1],
                _tabNames[2],
                _plan.HasAnyWork ? $"{_tabNames[3]} ●" : _tabNames[3]
            };

            _activeTab = GUILayout.Toolbar(_activeTab, dynamicTabs, GUILayout.Height(26));
        }

        // =========================================================================
        // TAB 0: MENU TREE & DETAIL INSPECTOR
        // =========================================================================
        private void DrawMenuTreeTab()
        {
            // Toolbar
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            EditorGUILayout.LabelField("検索:", GUILayout.Width(34));
            _menuSearch = EditorGUILayout.TextField(_menuSearch, EditorStyles.toolbarSearchField, GUILayout.Width(220));
            if (!string.IsNullOrEmpty(_menuSearch) && GUILayout.Button("×", EditorStyles.toolbarButton, GUILayout.Width(22)))
            {
                _menuSearch = string.Empty;
                GUI.FocusControl(null);
            }

            GUILayout.Space(8);
            if (GUILayout.Button("全て展開", EditorStyles.toolbarButton, GUILayout.Width(64)))
            {
                SetAllExpanded(_analysis.MenuTreeRoot, true);
            }
            if (GUILayout.Button("全て折畳", EditorStyles.toolbarButton, GUILayout.Width(64)))
            {
                SetAllExpanded(_analysis.MenuTreeRoot, false);
                _analysis.MenuTreeRoot.IsExpanded = true;
            }
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("メニュー選択を全解除", EditorStyles.toolbarButton, GUILayout.Width(130)))
            {
                _analysis.MenuTreeRoot.SetMarkedRecursive(false);
                RebuildPlan();
            }
            EditorGUILayout.EndHorizontal();

            // Legend bar explaining every badge clearly
            DrawMenuLegendBar();

            // Split pane: Left Tree (55%), Right Inspector (45%)
            EditorGUILayout.BeginHorizontal();

            // LEFT: Menu Tree
            EditorGUILayout.BeginVertical(GUILayout.Width(position.width * 0.56f));
            _menuTreeScroll = EditorGUILayout.BeginScrollView(_menuTreeScroll, EditorStyles.helpBox);

            if (_analysis.MenuTreeRoot.Children.Count == 0)
            {
                EditorGUILayout.HelpBox("メニュー項目が見つかりませんでした。", MessageType.Info);
            }
            else
            {
                DrawMenuNodeRecursive(_analysis.MenuTreeRoot, 0);
            }

            EditorGUILayout.EndScrollView();
            EditorGUILayout.EndVertical();

            // RIGHT: Selected Menu Detail Inspector
            EditorGUILayout.BeginVertical(GUILayout.ExpandWidth(true));
            _menuDetailScroll = EditorGUILayout.BeginScrollView(_menuDetailScroll, EditorStyles.helpBox);
            DrawSelectedMenuDetail();
            EditorGUILayout.EndScrollView();
            EditorGUILayout.EndVertical();

            EditorGUILayout.EndHorizontal();
        }

        private bool MatchesMenuSearch(MenuItemNode node, string query)
        {
            if (string.IsNullOrWhiteSpace(query)) return true;
            if (!string.IsNullOrEmpty(node.Name) && node.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            if (node.DirectParameters.Any(p => p.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0))
                return true;
            foreach (var child in node.Children)
            {
                if (MatchesMenuSearch(child, query)) return true;
            }
            return false;
        }

        private void DrawMenuNodeRecursive(MenuItemNode node, int depth)
        {
            if (node == null) return;
            if (!string.IsNullOrWhiteSpace(_menuSearch) && !MatchesMenuSearch(node, _menuSearch))
            {
                return;
            }

            bool isRemoved = _plan != null && _plan.AllRemovedMenuIds.Contains(node.Id);
            bool isAutoPruned = _plan != null && _plan.AutoPrunedSubMenus.Contains(node);
            bool isSelected = _selectedMenuNode == node;

            Rect rowRect = EditorGUILayout.BeginHorizontal(GUILayout.Height(24));

            // Row background highlight
            if (Event.current.type == EventType.Repaint)
            {
                if (isSelected)
                {
                    EditorGUI.DrawRect(rowRect, new Color(0.24f, 0.44f, 0.72f, 0.45f));
                }
                else if (isRemoved)
                {
                    EditorGUI.DrawRect(rowRect, new Color(0.75f, 0.22f, 0.22f, 0.28f));
                }
            }

            GUILayout.Space(depth * 16 + 4);

            // Foldout toggle if has children
            if (node.Children.Count > 0)
            {
                Rect foldRect = GUILayoutUtility.GetRect(14f, 18f, GUILayout.Width(14f));
                node.IsExpanded = EditorGUI.Foldout(foldRect, node.IsExpanded, GUIContent.none, true);
            }
            else
            {
                GUILayout.Space(16);
            }

            // Delete Checkbox (not on Virtual Root)
            if (!node.IsVirtualContainer)
            {
                bool parentRemoved = node.Parent != null && _plan != null && _plan.AllRemovedMenuIds.Contains(node.Parent.Id) && !node.Parent.IsVirtualContainer;
                using (new EditorGUI.DisabledScope(parentRemoved))
                {
                    EditorGUI.BeginChangeCheck();
                    bool newMark = EditorGUILayout.Toggle(node.MarkedForDeletion || parentRemoved, GUILayout.Width(18));
                    if (EditorGUI.EndChangeCheck())
                    {
                        node.SetMarkedRecursive(newMark);
                        RebuildPlan();
                    }
                }
            }
            else
            {
                GUILayout.Space(20);
            }

            // Icon thumbnail
            if (node.Icon != null)
            {
                Rect iconRect = GUILayoutUtility.GetRect(18, 18, GUILayout.Width(18), GUILayout.Height(18));
                GUI.DrawTexture(iconRect, node.Icon, ScaleMode.ScaleToFit);
            }

            // Source Badge ([VRC] / [MA])
            if (node.IsVirtualContainer)
            {
                DrawBadge("ROOT", new Color(0.35f, 0.35f, 0.42f), 0f, "アバターのルート ExpressionsMenu");
            }
            else if (node.IsModularAvatar)
            {
                DrawBadge("MA", new Color(0.55f, 0.32f, 0.75f), 0f, "Modular Avatar (Menu Installer / Menu Item) 由来のメニュー");
            }
            else
            {
                DrawBadge("VRC", new Color(0.22f, 0.48f, 0.78f), 0f, "VRCAvatarDescriptor 標準の ExpressionsMenu 由来");
            }

            // Control Type short tag
            if (!node.IsVirtualContainer)
            {
                string typeTag = FormatControlTypeShort(node);
                DrawBadge(typeTag, new Color(0.28f, 0.28f, 0.32f), 0f, $"コントロール種別: {typeTag}");
            }

            // Name button (click to inspect!)
            string displayName = node.Name;
            if (isAutoPruned) displayName += "  [空サブメニュー自動削除]";
            if (GUILayout.Button(displayName, EditorStyles.label, GUILayout.ExpandWidth(true)))
            {
                _selectedMenuNode = node;
            }

            // Right-side summary badges (param count, layer count, bit cost)
            if (!node.IsVirtualContainer)
            {
                var subParams = node.Children.Count > 0 ? node.CollectSubtreeParameters() : node.DirectParameters;
                int paramCount = subParams.Count;
                int layerCount = CountLinkedLayersForParams(subParams);
                int bitCost = SumSyncedBitsForParams(subParams);

                if (paramCount > 0)
                {
                    DrawBadge(
                        $"Param:{paramCount}",
                        new Color(0.24f, 0.42f, 0.36f),
                        0f,
                        $"使用パラメーター数: {paramCount}個\nこのメニュー{(node.Children.Count > 0 ? "(および配下)" : "")}が操作するパラメーターの数");
                }
                if (layerCount > 0)
                {
                    DrawBadge(
                        $"Layer:{layerCount}",
                        new Color(0.42f, 0.36f, 0.22f),
                        0f,
                        $"連動Animatorレイヤー数: {layerCount}個\nクリックして右ペインで各レイヤーが操作している対象(オブジェクト/BlendShape/Clip等)を確認できます");
                }
                if (bitCost > 0)
                {
                    DrawBadge(
                        $"{bitCost} bit",
                        new Color(0.25f, 0.45f, 0.65f),
                        0f,
                        $"Synced Memory消費量: {bitCost} bit (上限256 bit)\nこのメニュー専用パラメーターであれば削除時にこの分が節約されます");
                }
                if (node.HasMaReactiveComponents)
                {
                    DrawBadge(
                        "Reactive",
                        new Color(0.65f, 0.38f, 0.18f),
                        0f,
                        $"MA Reactiveコンポーネント ({string.Join(", ", node.MaReactiveComponentNames)}) が付いています");
                }
            }

            EditorGUILayout.EndHorizontal();

            // Recurse children
            if (node.IsExpanded)
            {
                foreach (var child in node.Children)
                {
                    DrawMenuNodeRecursive(child, depth + 1);
                }
            }
        }

        private void DrawSelectedMenuDetail()
        {
            if (_selectedMenuNode == null)
            {
                EditorGUILayout.LabelField("メニュー詳細", _sectionTitleStyle);
                EditorGUILayout.Space(8);
                EditorGUILayout.LabelField(
                    "左側のメニュー一覧から項目をクリックすると、\nそのメニューが制御しているパラメーター・Animatorレイヤー・Direct BlendTreeの紐づけ詳細を確認できます。\n\n" +
                    "不要なメニューのチェックボックスを ON にすると、他で使われていないパラメーターとAnimatorレイヤーが自動で連動選択されます。",
                    _richLabelStyle);
                return;
            }

            var node = _selectedMenuNode;

            // Header
            EditorGUILayout.BeginHorizontal();
            if (node.Icon != null)
            {
                Rect r = GUILayoutUtility.GetRect(32, 32, GUILayout.Width(32), GUILayout.Height(32));
                GUI.DrawTexture(r, node.Icon, ScaleMode.ScaleToFit);
            }
            EditorGUILayout.BeginVertical();
            EditorGUILayout.LabelField(node.Name, _headerTitleStyle);
            EditorGUILayout.LabelField(
                $"種別: {FormatControlTypeShort(node)}   |   取得元: {(node.IsModularAvatar ? "Modular Avatar" : "VRC ExpressionsMenu")}",
                _dimLabelStyle);
            EditorGUILayout.EndVertical();

            // Ping source object/asset
            UnityEngine.Object pingTarget = node.IsModularAvatar
                ? (UnityEngine.Object)node.SourceGameObject
                : (UnityEngine.Object)node.SourceMenuAsset;
            if (pingTarget != null && GUILayout.Button("Ping", GUILayout.Width(48), GUILayout.Height(24)))
            {
                EditorGUIUtility.PingObject(pingTarget);
                Selection.activeObject = pingTarget;
            }
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.Space(6);

            if (node.HasMaReactiveComponents)
            {
                EditorGUILayout.HelpBox(
                    $"この MA MenuItem には Reactive コンポーネント ({string.Join(", ", node.MaReactiveComponentNames)}) が付いています。" +
                    "削除するとそのオブジェクト/マテリアル切替メニューも除去されます。",
                    MessageType.Info);
            }

            // Collect relevant parameters (direct, or subtree if SubMenu)
            bool isSubtree = node.Children.Count > 0;
            var paramNames = isSubtree ? node.CollectSubtreeParameters() : node.DirectParameters;

            // 1. Parameters Section
            EditorGUILayout.LabelField(
                isSubtree ? $"配下で使用しているパラメーター ({paramNames.Count})" : $"使用パラメーター ({paramNames.Count})",
                _sectionTitleStyle);

            if (paramNames.Count == 0)
            {
                EditorGUILayout.LabelField("  (パラメーターなし)", _dimLabelStyle);
            }
            else
            {
                foreach (var pName in paramNames.OrderBy(s => s, StringComparer.OrdinalIgnoreCase))
                {
                    if (!_analysis.Parameters.TryGetValue(pName, out var rec)) continue;
                    DrawParameterSummaryRowInDetail(rec, node);
                }
            }

            EditorGUILayout.Space(10);

            // 2. Linked Animator Layers Section
            var linkedLayers = new HashSet<AnimatorLayerRecord>();
            var linkedDbtBranches = new List<DirectBlendTreeBranchInfo>();
            var drivenSecondaryParams = new HashSet<string>(StringComparer.Ordinal);

            foreach (var pName in paramNames)
            {
                if (!_analysis.Parameters.TryGetValue(pName, out var rec)) continue;
                foreach (var usage in rec.LayerUsages)
                {
                    linkedLayers.Add(usage.Layer);
                    foreach (var dp in usage.Layer.DrivenParameters)
                    {
                        if (!paramNames.Contains(dp)) drivenSecondaryParams.Add(dp);
                    }
                    foreach (var br in usage.Layer.DirectBlendTreeBranches)
                    {
                        if (br.AllParameters.Contains(pName) && !linkedDbtBranches.Contains(br))
                        {
                            linkedDbtBranches.Add(br);
                        }
                    }
                }
                foreach (var mbt in rec.MergeBlendTreeUsages)
                {
                    foreach (var br in mbt.DirectBranches)
                    {
                        if (br.AllParameters.Contains(pName) && !linkedDbtBranches.Contains(br))
                        {
                            linkedDbtBranches.Add(br);
                        }
                    }
                }
            }

            EditorGUILayout.LabelField($"紐づく Animator レイヤー ({linkedLayers.Count})", _sectionTitleStyle);
            if (linkedLayers.Count == 0)
            {
                EditorGUILayout.LabelField("  (紐づくAnimatorレイヤーなし)", _dimLabelStyle);
            }
            else
            {
                foreach (var layer in linkedLayers.OrderBy(l => l.ControllerInfo.SourceLabel).ThenBy(l => l.LayerIndex))
                {
                    var removalEntry = _plan?.LayersToRemove.FirstOrDefault(e => e.Layer.Id == layer.Id);
                    bool willDeleteLayer = removalEntry != null;

                    EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                    EditorGUILayout.BeginHorizontal();

                    if (layer.ForceKeep)
                    {
                        DrawBadge("保護中", new Color(0.22f, 0.56f, 0.42f), 0f, "手動で削除対象から除外（保護）されています");
                    }
                    else if (willDeleteLayer)
                    {
                        DrawBadge("連動削除", new Color(0.8f, 0.25f, 0.25f), 0f, removalEntry.ReasonText);
                        DrawBadge(
                            AvCleanerPlanner.FormatSafetyLabel(removalEntry.Safety),
                            GetSafetyColor(removalEntry.Safety),
                            0f,
                            string.Join("\n", removalEntry.SafetyNotes));
                    }
                    else if (layer.IsSharedDirectBlendTreeLayer)
                    {
                        DrawBadge("DBT共有", new Color(0.28f, 0.52f, 0.72f), 0f, "複数のDirect BlendTreeブランチを共有するレイヤー（該当ブランチのみ個別削除）");
                    }
                    else
                    {
                        DrawBadge("維持", new Color(0.32f, 0.36f, 0.4f), 0f, "このレイヤーは削除されません");
                    }

                    EditorGUILayout.LabelField($"[{layer.LayerIndex}] {layer.LayerName}", EditorStyles.boldLabel);

                    // One-click "ForceKeep" protection toggle when layer is scheduled for removal or already ForceKeep
                    if (willDeleteLayer || layer.ForceKeep)
                    {
                        EditorGUI.BeginChangeCheck();
                        bool newKeep = GUILayout.Toggle(
                            layer.ForceKeep,
                            new GUIContent("残す(保護)", "チェックすると、メニューを削除してもこのAnimatorレイヤーは削除せず残します"),
                            "Button",
                            GUILayout.Width(76));
                        if (EditorGUI.EndChangeCheck())
                        {
                            layer.ForceKeep = newKeep;
                            if (newKeep) layer.ManualDelete = false;
                            RebuildPlan();
                        }
                    }

                    if (layer.ControllerInfo?.Controller != null && GUILayout.Button(new GUIContent("Ping", "AnimatorControllerアセットをProjectで強調表示"), GUILayout.Width(42)))
                    {
                        EditorGUIUtility.PingObject(layer.ControllerInfo.Controller);
                    }
                    EditorGUILayout.EndHorizontal();

                    EditorGUILayout.LabelField($"Controller: {layer.ControllerInfo.SourceLabel}  (States: {layer.StateCount})", _dimLabelStyle);

                    var usagesHere = paramNames
                        .Where(p => layer.ParameterUsageDetails.ContainsKey(p))
                        .Select(p => $"{p} [{string.Join("/", layer.ParameterUsageDetails[p])}]");
                    EditorGUILayout.LabelField("参照パラメーター: " + string.Join(", ", usagesHere), _dimLabelStyle);

                    // Other parameters in this same layer
                    var otherParams = layer.ReferencedParameters.Where(p => !paramNames.Contains(p)).ToList();
                    if (otherParams.Count > 0)
                    {
                        EditorGUILayout.LabelField("他パラメーター参照: " + string.Join(", ", otherParams.Take(6)) + (otherParams.Count > 6 ? " ..." : ""), _dimLabelStyle);
                    }

                    // Show deletion reason & safety notes clearly when scheduled for deletion
                    if (willDeleteLayer)
                    {
                        EditorGUILayout.LabelField("削除根拠: " + string.Join(" / ", removalEntry.SafetyNotes), _dimLabelStyle);
                    }

                    // Show WHAT THIS LAYER ACTUALLY ANIMATES (toggled objects, BlendShapes, Materials, Clips)
                    DrawLayerImpactDetails(layer.Impact, compact: false);

                    EditorGUILayout.EndVertical();
                }
            }

            // Direct BlendTree branches
            if (linkedDbtBranches.Count > 0)
            {
                EditorGUILayout.Space(6);
                EditorGUILayout.LabelField($"該当 Direct BlendTree ブランチ ({linkedDbtBranches.Count})", _sectionTitleStyle);
                foreach (var br in linkedDbtBranches)
                {
                    var brEntry = _plan?.DbtBranchesToRemove.FirstOrDefault(e => e.Branch.Id == br.Id);
                    bool willPrune = brEntry != null;
                    EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                    EditorGUILayout.BeginHorizontal();
                    if (br.ForceKeep)
                    {
                        DrawBadge("保護中", new Color(0.22f, 0.56f, 0.42f));
                    }
                    else
                    {
                        DrawBadge(willPrune ? "枝削除" : "DBT", willPrune ? new Color(0.8f, 0.3f, 0.25f) : new Color(0.3f, 0.45f, 0.6f));
                        if (willPrune)
                        {
                            DrawBadge(AvCleanerPlanner.FormatSafetyLabel(brEntry.Safety), GetSafetyColor(brEntry.Safety));
                        }
                    }
                    string owner = br.OwnerLayer != null ? br.OwnerLayer.LayerName : (br.OwnerMergeBlendTree?.SourceObject?.name ?? "MergeBT");
                    EditorGUILayout.LabelField($"{owner} → {br.ChildName}  (Param: {br.DirectBlendParameter})", EditorStyles.boldLabel);

                    if (willPrune || br.ForceKeep)
                    {
                        EditorGUI.BeginChangeCheck();
                        bool newKeep = GUILayout.Toggle(br.ForceKeep, new GUIContent("残す(保護)", "このDBTブランチを削除対象から除外します"), "Button", GUILayout.Width(76));
                        if (EditorGUI.EndChangeCheck())
                        {
                            br.ForceKeep = newKeep;
                            RebuildPlan();
                        }
                    }
                    EditorGUILayout.EndHorizontal();

                    DrawLayerImpactDetails(br.Impact, compact: true);
                    EditorGUILayout.EndVertical();
                }
            }

            // ParameterDriver secondary parameters
            if (drivenSecondaryParams.Count > 0)
            {
                EditorGUILayout.Space(6);
                EditorGUILayout.LabelField($"ParameterDriver 連鎖パラメーター ({drivenSecondaryParams.Count})", _sectionTitleStyle);
                foreach (var dp in drivenSecondaryParams)
                {
                    bool willDel = _plan != null && _plan.RemovedParameterNames.Contains(dp);
                    EditorGUILayout.BeginHorizontal();
                    DrawBadge(willDel ? "連鎖削除" : "Driver先", willDel ? new Color(0.8f, 0.3f, 0.25f) : new Color(0.45f, 0.4f, 0.65f));
                    EditorGUILayout.LabelField(dp, _dimLabelStyle);
                    EditorGUILayout.EndHorizontal();
                }
            }
        }

        private void DrawParameterSummaryRowInDetail(ParameterRecord rec, MenuItemNode contextNode)
        {
            bool willDelete = _plan != null && _plan.RemovedParameterNames.Contains(rec.Name);
            var subtreeIds = new HashSet<string>(contextNode.EnumerateSelfAndDescendants().Select(n => n.Id), StringComparer.Ordinal);
            var otherMenuNames = rec.UsedByMenuIds
                .Where(id => !subtreeIds.Contains(id))
                .Select(id => _analysis.MenuNodesById.TryGetValue(id, out var n) ? n.Name : id)
                .Distinct()
                .ToList();

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.BeginHorizontal();

            if (willDelete)
            {
                DrawBadge("連動削除", new Color(0.8f, 0.25f, 0.25f));
            }
            else if (rec.IsExternalProtected)
            {
                DrawBadge(rec.IsBuiltIn ? "ビルトイン" : "揺れ物/Contact", new Color(0.22f, 0.55f, 0.55f));
            }
            else if (otherMenuNames.Count > 0)
            {
                DrawBadge("他メニュー共有", new Color(0.28f, 0.5f, 0.78f));
            }
            else
            {
                DrawBadge("専用", new Color(0.32f, 0.52f, 0.34f));
            }

            EditorGUILayout.LabelField(rec.Name, EditorStyles.boldLabel);

            string syncLabel = rec.EffectiveSyncedBitCost > 0
                ? $"Synced ({rec.EffectiveSyncedBitCost} bit)"
                : (rec.InVrcExpressionParams || rec.MaEntries.Count > 0 ? "Local (0 bit)" : "Animatorのみ");
            EditorGUILayout.LabelField(syncLabel, _dimLabelStyle, GUILayout.Width(105));
            EditorGUILayout.EndHorizontal();

            if (otherMenuNames.Count > 0)
            {
                EditorGUILayout.LabelField($"共有元メニュー: {string.Join(", ", otherMenuNames.Take(4))}", _dimLabelStyle);
            }

            EditorGUILayout.EndVertical();
        }

        // =========================================================================
        // TAB 1: UNUSED ITEMS (ORPHAN PARAMETERS & LAYERS)
        // =========================================================================
        private void DrawUnusedTab()
        {
            var unusedParams = _analysis.ParameterList
                .Where(p => p.UnusedKind != UnusedParameterKind.None)
                .ToList();
            var unusedLayers = _analysis.AllLayers
                .Where(l => l.Category == LayerCategory.UnusedNoSource || l.Category == LayerCategory.EmptyLayer)
                .ToList();
            var protectedLayers = _analysis.AllLayers
                .Where(l => l.Category == LayerCategory.BuiltInOrDynamics || l.Category == LayerCategory.ConstantNoParameter)
                .ToList();

            _unusedScroll = EditorGUILayout.BeginScrollView(_unusedScroll);

            // Section 1: Unused Parameters
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField($"未使用パラメーター ({unusedParams.Count}件)", _sectionTitleStyle);
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("未使用パラメーターを全選択", GUILayout.Width(170)))
            {
                foreach (var p in unusedParams) p.ManualDeleteUnused = true;
                RebuildPlan();
            }
            if (GUILayout.Button("解除", GUILayout.Width(50)))
            {
                foreach (var p in unusedParams) p.ManualDeleteUnused = false;
                RebuildPlan();
            }
            EditorGUILayout.EndHorizontal();

            if (unusedParams.Count == 0)
            {
                EditorGUILayout.LabelField("  未使用パラメーターは検出されませんでした。", _dimLabelStyle);
            }
            else
            {
                foreach (var p in unusedParams)
                {
                    bool autoRemoved = _plan != null && _plan.RemovedParameterNames.Contains(p.Name) && !p.ManualDeleteUnused;
                    EditorGUILayout.BeginHorizontal();

                    using (new EditorGUI.DisabledScope(autoRemoved))
                    {
                        EditorGUI.BeginChangeCheck();
                        bool newVal = EditorGUILayout.Toggle(p.ManualDeleteUnused || autoRemoved, GUILayout.Width(18));
                        if (EditorGUI.EndChangeCheck())
                        {
                            p.ManualDeleteUnused = newVal;
                            RebuildPlan();
                        }
                    }

                    Color badgeCol = p.UnusedKind == UnusedParameterKind.CompletelyOrphan
                        ? new Color(0.75f, 0.3f, 0.25f)
                        : (p.UnusedKind == UnusedParameterKind.ParamsOnlyNotInAnimator ? new Color(0.75f, 0.55f, 0.2f) : new Color(0.55f, 0.42f, 0.72f));
                    DrawBadge(AvCleanerPlanner.FormatUnusedKind(p.UnusedKind), badgeCol, 155);

                    EditorGUILayout.LabelField(p.Name, EditorStyles.boldLabel, GUILayout.MinWidth(140));

                    if (p.EffectiveSyncedBitCost > 0)
                    {
                        DrawBadge($"Synced {p.EffectiveSyncedBitCost} bit", new Color(0.25f, 0.55f, 0.35f), 90, $"Synced Memory消費量: {p.EffectiveSyncedBitCost} bit");
                    }
                    else
                    {
                        DrawBadge("0 bit", new Color(0.32f, 0.32f, 0.32f), 46, "ネットワーク同期なし (Local / Animator専用)");
                    }

                    var defs = new List<string>();
                    if (p.InVrcExpressionParams) defs.Add("VRC Params");
                    if (p.MaEntries.Count > 0) defs.Add($"MA Params×{p.MaEntries.Count}");
                    if (p.AnimatorDefinitions.Count > 0) defs.Add($"Animator×{p.AnimatorDefinitions.Count}");
                    EditorGUILayout.LabelField(string.Join(", ", defs), _dimLabelStyle, GUILayout.Width(190));

                    EditorGUILayout.EndHorizontal();
                }
            }
            EditorGUILayout.EndVertical();

            EditorGUILayout.Space(8);

            // Section 2: Unused Animator Layers
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField($"未使用 / 空 Animator レイヤー ({unusedLayers.Count}件)", _sectionTitleStyle);
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("未使用レイヤーを全選択", GUILayout.Width(155)))
            {
                foreach (var l in unusedLayers) l.ManualDelete = true;
                RebuildPlan();
            }
            if (GUILayout.Button("解除", GUILayout.Width(50)))
            {
                foreach (var l in unusedLayers) l.ManualDelete = false;
                RebuildPlan();
            }
            EditorGUILayout.EndHorizontal();

            if (unusedLayers.Count == 0)
            {
                EditorGUILayout.LabelField("  未使用・空のAnimatorレイヤーは検出されませんでした。", _dimLabelStyle);
            }
            else
            {
                foreach (var layer in unusedLayers)
                {
                    bool autoRemoved = _plan != null && _plan.RemovedLayerIds.Contains(layer.Id) && !layer.ManualDelete;
                    EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                    EditorGUILayout.BeginHorizontal();

                    using (new EditorGUI.DisabledScope(autoRemoved))
                    {
                        EditorGUI.BeginChangeCheck();
                        bool newVal = EditorGUILayout.Toggle(layer.ManualDelete || autoRemoved, GUILayout.Width(18));
                        if (EditorGUI.EndChangeCheck())
                        {
                            layer.ManualDelete = newVal;
                            if (newVal) layer.ForceKeep = false;
                            RebuildPlan();
                        }
                    }

                    DrawBadge(
                        AvCleanerPlanner.FormatLayerCategory(layer.Category),
                        layer.Category == LayerCategory.EmptyLayer ? new Color(0.6f, 0.45f, 0.25f) : new Color(0.75f, 0.3f, 0.25f),
                        130);

                    EditorGUILayout.LabelField($"[{layer.LayerIndex}] {layer.LayerName}", EditorStyles.boldLabel, GUILayout.MinWidth(140));
                    EditorGUILayout.LabelField(layer.ControllerInfo.SourceLabel, _dimLabelStyle, GUILayout.Width(190));

                    if (layer.ReferencedParameters.Count > 0)
                    {
                        EditorGUILayout.LabelField("参照: " + string.Join(", ", layer.ReferencedParameters.Take(3)), _dimLabelStyle, GUILayout.Width(160));
                    }

                    if (layer.ControllerInfo?.Controller != null && GUILayout.Button("Ping", GUILayout.Width(42)))
                    {
                        EditorGUIUtility.PingObject(layer.ControllerInfo.Controller);
                    }

                    EditorGUILayout.EndHorizontal();

                    if (layer.Impact != null)
                    {
                        EditorGUILayout.LabelField("    操作内容: " + layer.Impact.BuildOneLineSummary(), _dimLabelStyle);
                    }
                    EditorGUILayout.EndVertical();
                }
            }
            EditorGUILayout.EndVertical();

            EditorGUILayout.Space(8);

            // Section 3: Protected system / dynamics / constant layers (info foldout)
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            _foldProtectedLayers = EditorGUILayout.Foldout(
                _foldProtectedLayers,
                $"安全保護されているレイヤー ({protectedLayers.Count}件 — ビルトイン / PhysBone・Contact / 常時再生)",
                true);
            if (_foldProtectedLayers)
            {
                foreach (var layer in protectedLayers)
                {
                    EditorGUILayout.BeginHorizontal();
                    DrawBadge(AvCleanerPlanner.FormatLayerCategory(layer.Category), new Color(0.24f, 0.5f, 0.52f), 130);
                    EditorGUILayout.LabelField($"[{layer.LayerIndex}] {layer.LayerName}", GUILayout.MinWidth(140));
                    EditorGUILayout.LabelField(layer.ControllerInfo.SourceLabel, _dimLabelStyle, GUILayout.Width(200));
                    if (layer.ReferencedParameters.Count > 0)
                    {
                        EditorGUILayout.LabelField(string.Join(", ", layer.ReferencedParameters.Take(4)), _dimLabelStyle);
                    }
                    EditorGUILayout.EndHorizontal();
                }
            }
            EditorGUILayout.EndVertical();

            EditorGUILayout.EndScrollView();
        }

        // =========================================================================
        // TAB 2: ALL PARAMETERS & ANIMATOR LAYERS CROSS-REFERENCE
        // =========================================================================
        private void DrawAllInspectorTab()
        {
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            _allSubTab = GUILayout.Toolbar(_allSubTab, new[]
            {
                $"パラメーター一覧 ({_analysis.ParameterList.Count})",
                $"Animatorレイヤー一覧 ({_analysis.AllLayers.Count})"
            }, EditorStyles.toolbarButton, GUILayout.Width(320));

            GUILayout.Space(8);
            EditorGUILayout.LabelField("検索:", GUILayout.Width(34));
            _allSearch = EditorGUILayout.TextField(_allSearch, EditorStyles.toolbarSearchField, GUILayout.Width(180));

            GUILayout.Space(8);
            if (_allSubTab == 0)
            {
                _paramFilterIndex = EditorGUILayout.Popup(_paramFilterIndex, new[]
                {
                    "フィルタ: すべて",
                    "メニュー連動のみ",
                    "未使用のみ",
                    "ビルトイン / 揺れ物",
                    "削除予定のみ"
                }, EditorStyles.toolbarPopup, GUILayout.Width(150));
            }
            else
            {
                _layerFilterIndex = EditorGUILayout.Popup(_layerFilterIndex, new[]
                {
                    "フィルタ: すべて",
                    "メニュー連動のみ",
                    "未使用 / 空レイヤー",
                    "ビルトイン / 常時再生",
                    "削除予定のみ"
                }, EditorStyles.toolbarPopup, GUILayout.Width(150));
            }

            GUILayout.FlexibleSpace();
            EditorGUILayout.EndHorizontal();

            _allListScroll = EditorGUILayout.BeginScrollView(_allListScroll);
            if (_allSubTab == 0)
            {
                DrawAllParametersTable();
            }
            else
            {
                DrawAllLayersTable();
            }
            EditorGUILayout.EndScrollView();
        }

        private void DrawAllParametersTable()
        {
            foreach (var p in _analysis.ParameterList)
            {
                if (!string.IsNullOrWhiteSpace(_allSearch) &&
                    p.Name.IndexOf(_allSearch, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                bool scheduledDelete = _plan != null && _plan.RemovedParameterNames.Contains(p.Name);

                if (_paramFilterIndex == 1 && p.UsedByMenuIds.Count == 0) continue;
                if (_paramFilterIndex == 2 && p.UnusedKind == UnusedParameterKind.None) continue;
                if (_paramFilterIndex == 3 && !p.IsExternalProtected) continue;
                if (_paramFilterIndex == 4 && !scheduledDelete) continue;

                Rect rowRect = EditorGUILayout.BeginHorizontal(EditorStyles.helpBox);
                if (scheduledDelete && Event.current.type == EventType.Repaint)
                {
                    EditorGUI.DrawRect(rowRect, new Color(0.75f, 0.22f, 0.22f, 0.22f));
                }

                // Manual delete checkbox for unused non-protected params
                if (!p.IsExternalProtected && p.UsedByMenuIds.Count == 0)
                {
                    EditorGUI.BeginChangeCheck();
                    bool newVal = EditorGUILayout.Toggle(p.ManualDeleteUnused, GUILayout.Width(18));
                    if (EditorGUI.EndChangeCheck())
                    {
                        p.ManualDeleteUnused = newVal;
                        RebuildPlan();
                    }
                }
                else
                {
                    GUILayout.Space(22);
                }

                // Name
                EditorGUILayout.LabelField(p.Name, EditorStyles.boldLabel, GUILayout.Width(190));

                // Status badges
                if (scheduledDelete) DrawBadge("削除予定", new Color(0.82f, 0.25f, 0.25f), 58);
                if (p.IsBuiltIn) DrawBadge("BuiltIn", new Color(0.22f, 0.52f, 0.55f), 48);
                if (p.IsDynamics) DrawBadge("Dynamics", new Color(0.28f, 0.55f, 0.42f), 62);
                if (p.UsedByMenuIds.Count > 0) DrawBadge($"Menu×{p.UsedByMenuIds.Count}", new Color(0.24f, 0.48f, 0.78f), 58);
                if (p.LayerUsages.Count > 0) DrawBadge($"Layer×{p.LayerUsages.Count}", new Color(0.45f, 0.38f, 0.24f), 60);
                if (p.UnusedKind != UnusedParameterKind.None) DrawBadge("未使用", new Color(0.72f, 0.45f, 0.2f), 46);
                if (p.EffectiveSyncedBitCost > 0) DrawBadge($"{p.EffectiveSyncedBitCost} bit", new Color(0.28f, 0.5f, 0.35f), 46, $"Synced Memory消費量: {p.EffectiveSyncedBitCost} bit");

                // References summary
                var menuNames = p.UsedByMenuIds
                    .Select(id => _analysis.MenuNodesById.TryGetValue(id, out var n) ? n.Name : id)
                    .Distinct()
                    .Take(3)
                    .ToList();
                var layerNames = p.LayerUsages.Select(u => u.Layer.LayerName).Distinct().Take(3).ToList();

                string summary = string.Empty;
                if (menuNames.Count > 0) summary += $"Menu: {string.Join(", ", menuNames)}  ";
                if (layerNames.Count > 0) summary += $"Layer: {string.Join(", ", layerNames)}";
                if (p.DynamicsSources.Count > 0) summary += $"[{string.Join(", ", p.DynamicsSources.Take(2))}]";

                EditorGUILayout.LabelField(summary, _dimLabelStyle);
                EditorGUILayout.EndHorizontal();
            }
        }

        private void DrawAllLayersTable()
        {
            foreach (var ctrl in _analysis.Controllers)
            {
                var matchingLayers = ctrl.Layers.Where(layer =>
                {
                    if (!string.IsNullOrWhiteSpace(_allSearch) &&
                        layer.LayerName.IndexOf(_allSearch, StringComparison.OrdinalIgnoreCase) < 0 &&
                        !layer.ReferencedParameters.Any(p => p.IndexOf(_allSearch, StringComparison.OrdinalIgnoreCase) >= 0))
                        return false;

                    bool scheduledDelete = _plan != null && _plan.RemovedLayerIds.Contains(layer.Id);
                    if (_layerFilterIndex == 1 && layer.Category != LayerCategory.MenuControlled) return false;
                    if (_layerFilterIndex == 2 && layer.Category != LayerCategory.UnusedNoSource && layer.Category != LayerCategory.EmptyLayer) return false;
                    if (_layerFilterIndex == 3 && layer.Category != LayerCategory.BuiltInOrDynamics && layer.Category != LayerCategory.ConstantNoParameter) return false;
                    if (_layerFilterIndex == 4 && !scheduledDelete) return false;
                    return true;
                }).ToList();

                if (matchingLayers.Count == 0) continue;

                EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                EditorGUILayout.BeginHorizontal();
                EditorGUILayout.LabelField($"{ctrl.SourceLabel}  ({matchingLayers.Count} / {ctrl.Layers.Count} レイヤー)", _sectionTitleStyle);
                if (ctrl.Controller != null && GUILayout.Button("Ping Controller", GUILayout.Width(105)))
                {
                    EditorGUIUtility.PingObject(ctrl.Controller);
                }
                EditorGUILayout.EndHorizontal();

                foreach (var layer in matchingLayers)
                {
                    bool scheduledDelete = _plan != null && _plan.RemovedLayerIds.Contains(layer.Id);
                    bool autoRemoved = scheduledDelete && !layer.ManualDelete;

                    Rect rowRect = EditorGUILayout.BeginHorizontal();
                    if (scheduledDelete && Event.current.type == EventType.Repaint)
                    {
                        EditorGUI.DrawRect(rowRect, new Color(0.75f, 0.22f, 0.22f, 0.22f));
                    }

                    using (new EditorGUI.DisabledScope(autoRemoved))
                    {
                        EditorGUI.BeginChangeCheck();
                        bool newVal = EditorGUILayout.Toggle(layer.ManualDelete || autoRemoved, GUILayout.Width(18));
                        if (EditorGUI.EndChangeCheck())
                        {
                            layer.ManualDelete = newVal;
                            if (newVal) layer.ForceKeep = false;
                            RebuildPlan();
                        }
                    }

                    string impactTip = layer.Impact != null ? layer.Impact.BuildOneLineSummary() : "";
                    EditorGUILayout.LabelField(new GUIContent($"[{layer.LayerIndex}] {layer.LayerName}", $"操作内容: {impactTip}"), EditorStyles.boldLabel, GUILayout.Width(185));

                    if (layer.ForceKeep) DrawBadge("保護中", new Color(0.22f, 0.56f, 0.42f), 50, "手動で削除対象から除外されています");
                    else if (scheduledDelete) DrawBadge("削除予定", new Color(0.82f, 0.25f, 0.25f), 58);
                    DrawBadge(AvCleanerPlanner.FormatLayerCategory(layer.Category), GetLayerCategoryColor(layer.Category), 118);
                    if (layer.IsSharedDirectBlendTreeLayer) DrawBadge($"DBT({layer.DirectBlendTreeBranches.Count})", new Color(0.28f, 0.52f, 0.72f), 56, "Direct BlendTree 共有レイヤー");
                    if (layer.TargetedByLayerControl) DrawBadge("LC対象", new Color(0.55f, 0.42f, 0.22f), 48, "他レイヤーの VRCAnimatorLayerControl から参照されています");

                    string paramSummary = layer.ReferencedParameters.Count > 0
                        ? "Params: " + string.Join(", ", layer.ReferencedParameters.Take(3)) + (layer.ReferencedParameters.Count > 3 ? $" (+{layer.ReferencedParameters.Count - 3})" : "")
                        : $"(引数なし / States:{layer.StateCount})";
                    if (!string.IsNullOrEmpty(impactTip))
                    {
                        paramSummary += "  |  " + impactTip;
                    }
                    EditorGUILayout.LabelField(new GUIContent(paramSummary, paramSummary), _dimLabelStyle);

                    EditorGUILayout.EndHorizontal();
                }

                EditorGUILayout.EndVertical();
                EditorGUILayout.Space(4);
            }
        }

        // =========================================================================
        // TAB 3: PREVIEW & APPLY
        // =========================================================================
        private void DrawPreviewAndApplyTab()
        {
            _previewScroll = EditorGUILayout.BeginScrollView(_previewScroll);

            // 1. Apply Mode & Options Box
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("適用設定", _sectionTitleStyle);
            EditorGUILayout.Space(4);

            EditorGUI.BeginChangeCheck();
            int modeIdx = GUILayout.Toolbar(
                _options.ApplyMode == ApplyMode.CloneAssetsSafe ? 0 : 1,
                new[] { "複製して安全に適用（推奨・元アセット保護）", "直接編集（元アセットを直接書き換え）" },
                GUILayout.Height(24));
            if (EditorGUI.EndChangeCheck())
            {
                _options.ApplyMode = modeIdx == 0 ? ApplyMode.CloneAssetsSafe : ApplyMode.DirectEdit;
            }

            if (_options.ApplyMode == ApplyMode.CloneAssetsSafe)
            {
                EditorGUILayout.BeginHorizontal();
                _options.OutputBaseFolder = EditorGUILayout.TextField("複製アセット出力先", _options.OutputBaseFolder);
                if (GUILayout.Button("選択", GUILayout.Width(48)))
                {
                    string selected = EditorUtility.OpenFolderPanel("出力先フォルダ（Assets配下）", "Assets", "");
                    if (!string.IsNullOrEmpty(selected))
                    {
                        string dataPath = Application.dataPath.Replace('\\', '/');
                        selected = selected.Replace('\\', '/');
                        if (selected.StartsWith(dataPath, StringComparison.OrdinalIgnoreCase))
                        {
                            _options.OutputBaseFolder = "Assets" + selected.Substring(dataPath.Length);
                        }
                        else
                        {
                            EditorUtility.DisplayDialog("AvCleaner", "プロジェクト内の Assets フォルダ配下を選択してください。", "OK");
                        }
                    }
                }
                EditorGUILayout.EndHorizontal();
            }
            else
            {
                EditorGUILayout.HelpBox(
                    "直接編集モード: 元の ExpressionsMenu / ExpressionParameters / AnimatorController アセットを直接変更します。" +
                    "実行前にバックアップまたはバージョン管理の確認を推奨します。",
                    MessageType.Warning);
            }

            EditorGUILayout.Space(4);
            EditorGUI.BeginChangeCheck();
            _options.AutoPruneEmptySubMenus = EditorGUILayout.ToggleLeft("中身が空になったサブメニューも自動削除する", _options.AutoPruneEmptySubMenus);
            _options.RemapLayerControlIndices = EditorGUILayout.ToggleLeft("レイヤー削除時に VRCAnimatorLayerControl のレイヤー番号を自動補正する", _options.RemapLayerControlIndices);
            _options.DuplicateAvatarInScene = EditorGUILayout.ToggleLeft("適用前にシーン上のアバターを複製する（元アバターを非表示化）", _options.DuplicateAvatarInScene);
#if AVCLEANER_MODULAR_AVATAR
            _options.DestroyMaMenuItemComponent = EditorGUILayout.ToggleLeft("MA MenuItem / Installer 削除時にコンポーネントを削除する（OFFで無効化のみ）", _options.DestroyMaMenuItemComponent);
            _options.RemoveEmptyMaMergeAnimator = EditorGUILayout.ToggleLeft("全レイヤー削除された MA MergeAnimator を自動削除/無効化する", _options.RemoveEmptyMaMergeAnimator);
#endif
            if (EditorGUI.EndChangeCheck())
            {
                RebuildPlan();
            }
            EditorGUILayout.EndVertical();

            EditorGUILayout.Space(6);

            // 2. Impact Overview Cards
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("削除プレビュー サマリー", _sectionTitleStyle);
            EditorGUILayout.Space(4);

            EditorGUILayout.BeginHorizontal();
            DrawStatBox("Synced Bits", $"{_plan.CurrentSyncedBits} → {_plan.AfterSyncedBits}",
                _plan.RemovedSyncedBits > 0 ? $"-{_plan.RemovedSyncedBits} bits 削減" : "変化なし",
                _plan.RemovedSyncedBits > 0 ? new Color(0.25f, 0.72f, 0.35f) : Color.gray);
            DrawStatBox("削除メニュー", $"{_plan.MenusToRemove.Count + _plan.AutoPrunedSubMenus.Count} 件",
                $"空サブ自動: {_plan.AutoPrunedSubMenus.Count}",
                new Color(0.85f, 0.38f, 0.35f));
            DrawStatBox("削除パラメーター", $"{_plan.ParametersToRemove.Count} 件",
                $"VRC:{_plan.RemovedVrcExpressionParamsCount} MA:{_plan.RemovedMaParamsCount} Anim:{_plan.RemovedAnimatorParamsCount}",
                new Color(0.85f, 0.55f, 0.25f));
            DrawStatBox("削除レイヤー / DBT", $"{_plan.LayersToRemove.Count} L / {_plan.DbtBranchesToRemove.Count} 枝",
                $"影響Controller: {_plan.AffectedControllersCount}",
                new Color(0.65f, 0.42f, 0.85f));
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.EndVertical();

            EditorGUILayout.Space(6);

            if (!_plan.HasAnyWork)
            {
                EditorGUILayout.HelpBox("現在、削除対象が選択されていません。「メニュー別」タブまたは「未使用アイテム」タブで削除したい項目にチェックを入れてください。", MessageType.Info);
            }
            else
            {
                // Detailed Preview Lists
                DrawPreviewDetailSection(
                    ref _foldPreviewMenus,
                    $"削除されるメニュー項目 ({_plan.MenusToRemove.Count + _plan.AutoPrunedSubMenus.Count}件)",
                    () =>
                    {
                        foreach (var m in _plan.MenusToRemove)
                        {
                            EditorGUILayout.LabelField($"・[{(m.IsModularAvatar ? "MA" : "VRC")}] {m.Name} ({FormatControlTypeShort(m)})", _dimLabelStyle);
                        }
                        foreach (var m in _plan.AutoPrunedSubMenus)
                        {
                            EditorGUILayout.LabelField($"・[空サブメニュー自動削除] {m.Name}", _dimLabelStyle);
                        }
                    });

                DrawPreviewDetailSection(
                    ref _foldPreviewParams,
                    $"削除されるパラメーター ({_plan.ParametersToRemove.Count}件)",
                    () =>
                    {
                        foreach (var pe in _plan.ParametersToRemove)
                        {
                            string bits = pe.Parameter.EffectiveSyncedBitCost > 0 ? $" [{pe.Parameter.EffectiveSyncedBitCost} bit]" : "";
                            EditorGUILayout.LabelField($"・{pe.Parameter.Name}{bits}  —  {pe.ReasonText}", _dimLabelStyle);
                        }
                    });

                if (_plan.ProtectedSharedParameters.Count > 0)
                {
                    DrawPreviewDetailSection(
                        ref _foldPreviewProtectedParams,
                        $"共有・保護のため維持されるパラメーター ({_plan.ProtectedSharedParameters.Count}件)",
                        () =>
                        {
                            foreach (var notice in _plan.ProtectedSharedParameters)
                            {
                                EditorGUILayout.LabelField(
                                    $"・{notice.Parameter.Name}  (維持理由: {string.Join(" / ", notice.KeptByReasons)})",
                                    _dimLabelStyle);
                            }
                        });
                }

                DrawPreviewDetailSection(
                    ref _foldPreviewLayers,
                    $"削除される Animator レイヤー ({_plan.LayersToRemove.Count}件) / DBTブランチ ({_plan.DbtBranchesToRemove.Count}件) — 中身を確認し不要なら「残す(保護)」可能",
                    () =>
                    {
                        if (_plan.LayersToRemove.Count == 0 && _plan.DbtBranchesToRemove.Count == 0)
                        {
                            EditorGUILayout.LabelField("  削除されるAnimatorレイヤー / DBTブランチはありません。", _dimLabelStyle);
                        }

                        // Snapshot list so toggling ForceKeep inside loop doesn't mutate enumerated collection
                        var layerEntries = _plan.LayersToRemove.ToList();
                        bool needsRebuild = false;

                        foreach (var lr in layerEntries)
                        {
                            var layer = lr.Layer;
                            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                            EditorGUILayout.BeginHorizontal();

                            DrawBadge(
                                AvCleanerPlanner.FormatSafetyLabel(lr.Safety),
                                GetSafetyColor(lr.Safety),
                                62,
                                string.Join("\n", lr.SafetyNotes));

                            EditorGUILayout.LabelField(
                                $"[{layer.ControllerInfo.SourceLabel}] L{layer.LayerIndex}: {layer.LayerName}",
                                EditorStyles.boldLabel);

                            if (GUILayout.Button(new GUIContent("残す(保護)", "このレイヤーを削除対象から除外して維持します"), GUILayout.Width(76)))
                            {
                                layer.ForceKeep = true;
                                layer.ManualDelete = false;
                                needsRebuild = true;
                            }

                            if (layer.ControllerInfo?.Controller != null && GUILayout.Button("Ping", GUILayout.Width(42)))
                            {
                                EditorGUIUtility.PingObject(layer.ControllerInfo.Controller);
                            }

                            EditorGUILayout.EndHorizontal();

                            EditorGUILayout.LabelField($"削除理由: {lr.ReasonText}", _dimLabelStyle);
                            EditorGUILayout.LabelField($"判定メモ: {string.Join(" / ", lr.SafetyNotes)}", _dimLabelStyle);

                            DrawLayerImpactDetails(layer.Impact, compact: false);
                            EditorGUILayout.EndVertical();
                        }

                        var dbtEntries = _plan.DbtBranchesToRemove.ToList();
                        foreach (var brEntry in dbtEntries)
                        {
                            var br = brEntry.Branch;
                            string owner = br.OwnerLayer != null
                                ? $"{br.OwnerLayer.ControllerInfo.SourceLabel} / {br.OwnerLayer.LayerName}"
                                : $"MA MergeBlendTree ({br.OwnerMergeBlendTree?.SourceObject?.name})";

                            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                            EditorGUILayout.BeginHorizontal();

                            DrawBadge("DBT枝", new Color(0.55f, 0.38f, 0.72f), 50);
                            DrawBadge(AvCleanerPlanner.FormatSafetyLabel(brEntry.Safety), GetSafetyColor(brEntry.Safety), 62);
                            EditorGUILayout.LabelField($"{owner} → {br.ChildName}", EditorStyles.boldLabel);

                            if (GUILayout.Button(new GUIContent("残す(保護)", "このDBTブランチを削除対象から除外します"), GUILayout.Width(76)))
                            {
                                br.ForceKeep = true;
                                needsRebuild = true;
                            }
                            EditorGUILayout.EndHorizontal();

                            EditorGUILayout.LabelField($"削除理由: {brEntry.ReasonText}", _dimLabelStyle);
                            DrawLayerImpactDetails(br.Impact, compact: true);
                            EditorGUILayout.EndVertical();
                        }

                        if (needsRebuild)
                        {
                            RebuildPlan();
                        }
                    });

                // Show user ForceKeep protected layers if any exist
                var forceKeptLayers = _analysis.AllLayers.Where(l => l.ForceKeep).ToList();
                var forceKeptBranches = _analysis.AllLayers
                    .SelectMany(l => l.DirectBlendTreeBranches)
                    .Concat(_analysis.MergeBlendTrees.SelectMany(m => m.DirectBranches))
                    .Where(b => b.ForceKeep)
                    .ToList();

                if (forceKeptLayers.Count > 0 || forceKeptBranches.Count > 0)
                {
                    EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                    EditorGUILayout.LabelField($"手動で「残す(保護)」に設定中のレイヤー / ブランチ ({forceKeptLayers.Count + forceKeptBranches.Count}件)", _sectionTitleStyle);
                    bool changedKeep = false;
                    foreach (var l in forceKeptLayers)
                    {
                        EditorGUILayout.BeginHorizontal();
                        DrawBadge("保護中", new Color(0.22f, 0.56f, 0.42f), 56);
                        EditorGUILayout.LabelField($"[{l.ControllerInfo.SourceLabel}] L{l.LayerIndex}: {l.LayerName}", _dimLabelStyle);
                        if (GUILayout.Button("保護を解除", GUILayout.Width(80)))
                        {
                            l.ForceKeep = false;
                            changedKeep = true;
                        }
                        EditorGUILayout.EndHorizontal();
                    }
                    foreach (var b in forceKeptBranches)
                    {
                        EditorGUILayout.BeginHorizontal();
                        DrawBadge("保護中", new Color(0.22f, 0.56f, 0.42f), 56);
                        EditorGUILayout.LabelField($"[DBT枝] {b.ChildName} (Param: {b.DirectBlendParameter})", _dimLabelStyle);
                        if (GUILayout.Button("保護を解除", GUILayout.Width(80)))
                        {
                            b.ForceKeep = false;
                            changedKeep = true;
                        }
                        EditorGUILayout.EndHorizontal();
                    }
                    if (changedKeep) RebuildPlan();
                    EditorGUILayout.EndVertical();
                    EditorGUILayout.Space(3);
                }

                if (_plan.SharedLayersKept.Count > 0)
                {
                    DrawPreviewDetailSection(
                        ref _foldPreviewSharedLayers,
                        $"注意: 他パラメーターと共有しているため維持されるレイヤー ({_plan.SharedLayersKept.Count}件)",
                        () =>
                        {
                            foreach (var sl in _plan.SharedLayersKept)
                            {
                                EditorGUILayout.LabelField(
                                    $"・[{sl.Layer.ControllerInfo.SourceLabel}] {sl.Layer.LayerName}  (削除対象: {string.Join(", ", sl.DeletedParameters)} / 維持: {string.Join(", ", sl.KeptParameters.Take(4))})",
                                    _dimLabelStyle);
                            }
                        });
                }
            }

            EditorGUILayout.Space(8);

            // Execute Button
            using (new EditorGUI.DisabledScope(!_plan.HasAnyWork))
            {
                var prevBg = GUI.backgroundColor;
                GUI.backgroundColor = _options.ApplyMode == ApplyMode.CloneAssetsSafe
                    ? new Color(0.28f, 0.72f, 0.42f)
                    : new Color(0.88f, 0.32f, 0.28f);

                string btnLabel = _options.ApplyMode == ApplyMode.CloneAssetsSafe
                    ? "複製アセットを作成してクリーンアップを実行"
                    : "元アセットを直接編集してクリーンアップを実行";

                if (GUILayout.Button(btnLabel, GUILayout.Height(36)))
                {
                    ExecuteCleanupWithConfirmation();
                }
                GUI.backgroundColor = prevBg;
            }

            // Last Report Panel
            if (_lastReport != null)
            {
                EditorGUILayout.Space(8);
                DrawLastReportPanel();
            }

            EditorGUILayout.EndScrollView();
        }

        private void ExecuteCleanupWithConfirmation()
        {
            string modeDesc = _options.ApplyMode == ApplyMode.CloneAssetsSafe
                ? $"安全モード（アセットを {_options.OutputBaseFolder} へ複製して適用）"
                : "直接編集モード（元のアセットファイルを直接変更）";

            string msg =
                $"以下の内容でクリーンアップを実行します。\n\n" +
                $"モード: {modeDesc}\n" +
                $"・削除メニュー: {_plan.MenusToRemove.Count + _plan.AutoPrunedSubMenus.Count} 件\n" +
                $"・削除パラメーター: {_plan.ParametersToRemove.Count} 件 (Synced -{_plan.RemovedSyncedBits} bits)\n" +
                $"・削除レイヤー: {_plan.LayersToRemove.Count} 件 / DBTブランチ: {_plan.DbtBranchesToRemove.Count} 件\n\n" +
                "実行してもよろしいですか？";

            if (!EditorUtility.DisplayDialog("AvCleaner クリーンアップ実行確認", msg, "実行する", "キャンセル"))
            {
                return;
            }

            _lastReport = AvCleanerEngine.Apply(_analysis, _plan, _options);
            if (_lastReport.Success && _lastReport.TargetDescriptor != null)
            {
                _targetDescriptor = _lastReport.TargetDescriptor;
                RunAnalysis();
            }
            Repaint();
        }

        private void DrawLastReportPanel()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField(
                _lastReport.Success ? "クリーンアップ完了レポート" : "クリーンアップ結果 (警告/エラーあり)",
                _sectionTitleStyle);

            EditorGUILayout.LabelField(
                $"メニュー変更: {_lastReport.MenusModified} / 削除コントロール: {_lastReport.ControlsRemoved} / " +
                $"VRC Params削除: {_lastReport.ExpressionParamsRemoved} / MA Params削除: {_lastReport.MaParamsRemoved}",
                _dimLabelStyle);
            EditorGUILayout.LabelField(
                $"Controller変更: {_lastReport.ControllersModified} / レイヤー削除: {_lastReport.LayersRemoved} / " +
                $"DBT枝削除: {_lastReport.DbtBranchesRemoved} / Animator Param削除: {_lastReport.AnimatorParamsRemoved} / " +
                $"LayerControl補正: {_lastReport.LayerControlsRemapped}",
                _dimLabelStyle);

            if (!string.IsNullOrEmpty(_lastReport.OutputFolder))
            {
                EditorGUILayout.BeginHorizontal();
                EditorGUILayout.LabelField($"出力先: {_lastReport.OutputFolder}", _dimLabelStyle);
                if (GUILayout.Button("フォルダを表示", GUILayout.Width(100)))
                {
                    var folderObj = AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(_lastReport.OutputFolder);
                    if (folderObj != null) EditorGUIUtility.PingObject(folderObj);
                }
                EditorGUILayout.EndHorizontal();
            }

            foreach (var log in _lastReport.Logs)
            {
                EditorGUILayout.LabelField("• " + log, _dimLabelStyle);
            }
            foreach (var warn in _lastReport.Warnings)
            {
                EditorGUILayout.HelpBox(warn, MessageType.Warning);
            }

            EditorGUILayout.EndVertical();
        }

        // =========================================================================
        // UI HELPERS
        // =========================================================================
        private void DrawPreviewDetailSection(ref bool foldout, string title, Action drawBody)
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            foldout = EditorGUILayout.Foldout(foldout, title, true, EditorStyles.foldoutHeader);
            if (foldout)
            {
                EditorGUI.indentLevel++;
                drawBody?.Invoke();
                EditorGUI.indentLevel--;
            }
            EditorGUILayout.EndVertical();
            EditorGUILayout.Space(3);
        }

        private void DrawStatBox(string title, string bigValue, string subValue, Color accent)
        {
            EditorGUILayout.BeginVertical(_cardStyle, GUILayout.ExpandWidth(true));
            Rect bar = GUILayoutUtility.GetRect(10, 3, GUILayout.ExpandWidth(true));
            EditorGUI.DrawRect(bar, accent);
            EditorGUILayout.Space(2);
            EditorGUILayout.LabelField(title, _dimLabelStyle);
            EditorGUILayout.LabelField(bigValue, _headerTitleStyle);
            EditorGUILayout.LabelField(subValue, _dimLabelStyle);
            EditorGUILayout.EndVertical();
        }

        private void DrawMenuLegendBar()
        {
            EditorGUILayout.BeginHorizontal(EditorStyles.helpBox);
            EditorGUILayout.LabelField("凡例:", EditorStyles.miniBoldLabel, GUILayout.Width(32));

            DrawBadge("VRC", new Color(0.22f, 0.48f, 0.78f), 0f, "VRCAvatarDescriptor 標準メニュー");
            EditorGUILayout.LabelField("標準", _dimLabelStyle, GUILayout.Width(30));

            DrawBadge("MA", new Color(0.55f, 0.32f, 0.75f), 0f, "Modular Avatar 由来メニュー");
            EditorGUILayout.LabelField("MA", _dimLabelStyle, GUILayout.Width(24));

            DrawBadge("Param:数", new Color(0.24f, 0.42f, 0.36f), 0f, "メニューが使用しているパラメーター数");
            EditorGUILayout.LabelField("使用パラメーター数", _dimLabelStyle, GUILayout.Width(104));

            DrawBadge("Layer:数", new Color(0.42f, 0.36f, 0.22f), 0f, "連動しているAnimatorレイヤー数");
            EditorGUILayout.LabelField("連動レイヤー数", _dimLabelStyle, GUILayout.Width(82));

            DrawBadge("〇 bit", new Color(0.25f, 0.45f, 0.65f), 0f, "Synced Memory消費量 (上限256 bit)");
            EditorGUILayout.LabelField("同期メモリ消費", _dimLabelStyle, GUILayout.Width(82));

            DrawBadge("Reactive", new Color(0.65f, 0.38f, 0.18f), 0f, "MAのObjectToggle / ShapeChanger等が付いたメニュー");
            EditorGUILayout.LabelField("MA直接切替", _dimLabelStyle, GUILayout.Width(68));

            GUILayout.FlexibleSpace();
            EditorGUILayout.EndHorizontal();
        }

        private void DrawLayerImpactDetails(LayerAnimationImpact impact, bool compact)
        {
            if (impact == null) return;

            if (!impact.HasAnyEffect)
            {
                EditorGUILayout.LabelField("操作内容: アニメーション操作対象なし（空ステート / 未設定）", _dimLabelStyle);
                return;
            }

            // 1. Toggled GameObjects (clickable to select in Avatar Hierarchy!)
            if (impact.ToggledObjectPaths.Count > 0)
            {
                EditorGUILayout.BeginHorizontal();
                EditorGUILayout.LabelField("ON/OFF切替:", _dimLabelStyle, GUILayout.Width(76));
                int shown = 0;
                int maxShow = compact ? 3 : 6;
                foreach (var path in impact.ToggledObjectPaths)
                {
                    if (shown >= maxShow) break;
                    string leaf = LayerAnimationImpact.GetLeafName(path);
                    if (GUILayout.Button(
                        new GUIContent(leaf, $"クリックでアバター上のオブジェクトを選択:\n{(string.IsNullOrEmpty(path) ? "(Avatar Root)" : path)}"),
                        EditorStyles.miniButton,
                        GUILayout.ExpandWidth(false)))
                    {
                        PingAvatarChildByPath(path);
                    }
                    shown++;
                }
                if (impact.ToggledObjectPaths.Count > maxShow)
                {
                    EditorGUILayout.LabelField($"+他{impact.ToggledObjectPaths.Count - maxShow}件", _dimLabelStyle, GUILayout.Width(54));
                }
                GUILayout.FlexibleSpace();
                EditorGUILayout.EndHorizontal();
            }

            // 2. BlendShapes
            if (impact.BlendShapeSummaries.Count > 0)
            {
                int max = compact ? 2 : 4;
                string txt = string.Join(" / ", impact.BlendShapeSummaries.Take(max));
                if (impact.BlendShapeSummaries.Count > max) txt += $" (+他{impact.BlendShapeSummaries.Count - max}オブジェクト)";
                EditorGUILayout.LabelField($"BlendShape: {txt}", _dimLabelStyle);
            }

            // 3. Material Swaps (clickable)
            if (impact.MaterialSwapPaths.Count > 0)
            {
                EditorGUILayout.BeginHorizontal();
                EditorGUILayout.LabelField("Material切替:", _dimLabelStyle, GUILayout.Width(76));
                int shown = 0;
                int maxShow = compact ? 3 : 5;
                foreach (var path in impact.MaterialSwapPaths)
                {
                    if (shown >= maxShow) break;
                    string leaf = LayerAnimationImpact.GetLeafName(path);
                    if (GUILayout.Button(
                        new GUIContent(leaf, $"クリックでマテリアル切替対象を選択:\n{(string.IsNullOrEmpty(path) ? "(Avatar Root)" : path)}"),
                        EditorStyles.miniButton,
                        GUILayout.ExpandWidth(false)))
                    {
                        PingAvatarChildByPath(path);
                    }
                    shown++;
                }
                if (impact.MaterialSwapPaths.Count > maxShow)
                {
                    EditorGUILayout.LabelField($"+他{impact.MaterialSwapPaths.Count - maxShow}件", _dimLabelStyle, GUILayout.Width(54));
                }
                GUILayout.FlexibleSpace();
                EditorGUILayout.EndHorizontal();
            }

            // 4. Shader Properties
            if (impact.ShaderPropertySummaries.Count > 0)
            {
                int max = compact ? 2 : 4;
                string txt = string.Join(" / ", impact.ShaderPropertySummaries.Take(max));
                if (impact.ShaderPropertySummaries.Count > max) txt += $" (+他{impact.ShaderPropertySummaries.Count - max}件)";
                EditorGUILayout.LabelField($"Shader値: {txt}", _dimLabelStyle);
            }

            // 5. Other animated properties (Transform, PhysBone, Components, etc.)
            if (impact.OtherAnimatedSummaries.Count > 0)
            {
                int max = compact ? 2 : 4;
                string txt = string.Join(" / ", impact.OtherAnimatedSummaries.Take(max));
                if (impact.OtherAnimatedSummaries.Count > max) txt += $" (+他{impact.OtherAnimatedSummaries.Count - max}件)";
                EditorGUILayout.LabelField($"その他制御: {txt}", _dimLabelStyle);
            }

            // 6. VRC Special StateMachineBehaviours
            if (impact.SpecialBehaviours.Count > 0)
            {
                EditorGUILayout.LabelField("VRC特殊制御: " + string.Join(" / ", impact.SpecialBehaviours.Take(4)), _dimLabelStyle);
            }

            // 7. Used AnimationClips (clickable to Ping asset!)
            if (impact.Clips.Count > 0)
            {
                EditorGUILayout.BeginHorizontal();
                EditorGUILayout.LabelField($"Clip ({impact.Clips.Count}):", _dimLabelStyle, GUILayout.Width(76));
                int shown = 0;
                int maxShow = compact ? 3 : 5;
                foreach (var clip in impact.Clips)
                {
                    if (clip == null) continue;
                    if (shown >= maxShow) break;
                    if (GUILayout.Button(
                        new GUIContent(clip.name, $"クリックで AnimationClip を Project で強調表示:\n{AssetDatabase.GetAssetPath(clip)}"),
                        EditorStyles.miniButton,
                        GUILayout.ExpandWidth(false)))
                    {
                        EditorGUIUtility.PingObject(clip);
                    }
                    shown++;
                }
                if (impact.Clips.Count > maxShow)
                {
                    EditorGUILayout.LabelField($"+他{impact.Clips.Count - maxShow}個", _dimLabelStyle, GUILayout.Width(54));
                }
                GUILayout.FlexibleSpace();
                EditorGUILayout.EndHorizontal();
            }
        }

        private void PingAvatarChildByPath(string hierarchyPath)
        {
            if (_targetDescriptor == null) return;
            Transform target = string.IsNullOrEmpty(hierarchyPath)
                ? _targetDescriptor.transform
                : _targetDescriptor.transform.Find(hierarchyPath);

            if (target != null)
            {
                Selection.activeGameObject = target.gameObject;
                EditorGUIUtility.PingObject(target.gameObject);
            }
            else
            {
                Debug.LogWarning($"[AvCleaner] アバター内にオブジェクトが見つかりませんでした: {hierarchyPath}");
            }
        }

        private static Color GetSafetyColor(LayerDeleteSafety safety)
        {
            switch (safety)
            {
                case LayerDeleteSafety.Safe: return new Color(0.22f, 0.58f, 0.34f);
                case LayerDeleteSafety.Review: return new Color(0.75f, 0.54f, 0.16f);
                case LayerDeleteSafety.Caution: return new Color(0.82f, 0.26f, 0.24f);
                default: return Color.gray;
            }
        }

        private void DrawBadge(string text, Color bgColor, float fixedWidth = 0f, string tooltip = null)
        {
            var prevBg = GUI.backgroundColor;
            var prevContent = GUI.contentColor;

            GUIContent content = string.IsNullOrEmpty(tooltip) ? new GUIContent(text) : new GUIContent(text, tooltip);
            float w = fixedWidth > 0f ? fixedWidth : Mathf.Max(30f, _badgeStyle.CalcSize(content).x + 6f);
            Rect r = GUILayoutUtility.GetRect(w, 16f, GUILayout.Width(w), GUILayout.Height(16f));
            r.y += 2f;

            EditorGUI.DrawRect(r, bgColor);
            GUI.contentColor = Color.white;
            GUI.Label(r, content, _badgeStyle);

            GUI.backgroundColor = prevBg;
            GUI.contentColor = prevContent;
        }

        private static void SetAllExpanded(MenuItemNode node, bool expanded)
        {
            if (node == null) return;
            node.IsExpanded = expanded;
            foreach (var c in node.Children)
            {
                SetAllExpanded(c, expanded);
            }
        }

        private static string FormatControlTypeShort(MenuItemNode node)
        {
            if (node.SourceKind == MenuNodeSourceKind.MaMenuInstaller) return "Installer";
            if (node.SourceKind == MenuNodeSourceKind.MaMenuGroup) return "Group";
            switch (node.ControlType)
            {
                case VRCExpressionsMenu.Control.ControlType.Toggle: return "Toggle";
                case VRCExpressionsMenu.Control.ControlType.Button: return "Button";
                case VRCExpressionsMenu.Control.ControlType.SubMenu: return "SubMenu";
                case VRCExpressionsMenu.Control.ControlType.RadialPuppet: return "Radial";
                case VRCExpressionsMenu.Control.ControlType.TwoAxisPuppet: return "2-Axis";
                case VRCExpressionsMenu.Control.ControlType.FourAxisPuppet: return "4-Axis";
                default: return node.ControlType.ToString();
            }
        }

        private static Color GetLayerCategoryColor(LayerCategory cat)
        {
            switch (cat)
            {
                case LayerCategory.MenuControlled: return new Color(0.24f, 0.48f, 0.78f);
                case LayerCategory.BuiltInOrDynamics: return new Color(0.22f, 0.54f, 0.52f);
                case LayerCategory.ConstantNoParameter: return new Color(0.36f, 0.42f, 0.48f);
                case LayerCategory.DriverControlled: return new Color(0.5f, 0.36f, 0.72f);
                case LayerCategory.UnusedNoSource: return new Color(0.75f, 0.3f, 0.25f);
                case LayerCategory.EmptyLayer: return new Color(0.68f, 0.48f, 0.22f);
                default: return Color.gray;
            }
        }

        private int CountLinkedLayersForParams(HashSet<string> paramNames)
        {
            var layers = new HashSet<string>(StringComparer.Ordinal);
            foreach (var pName in paramNames)
            {
                if (_analysis.Parameters.TryGetValue(pName, out var rec))
                {
                    foreach (var u in rec.LayerUsages) layers.Add(u.Layer.Id);
                }
            }
            return layers.Count;
        }

        private int SumSyncedBitsForParams(HashSet<string> paramNames)
        {
            int sum = 0;
            foreach (var pName in paramNames)
            {
                if (_analysis.Parameters.TryGetValue(pName, out var rec))
                {
                    sum += rec.EffectiveSyncedBitCost;
                }
            }
            return sum;
        }
    }
}
