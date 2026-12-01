using UnityEngine;
using UnityEngine.UIElements;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEditor.UIElements;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GameRuleEditor.Core;
using GameRuleEditor.Controllers;

namespace GameRuleEditor.Windows
{
    /// <summary>
    /// Left panel — Actor hierarchy list with toolbar, context menus, and FAB.
    /// </summary>
    public class GameRuleHierarchyWindow : EditorWindow
    {
        private EditorContext context;
        private ProjectController controller;

        private VisualElement actorListContainer;
        private ScrollView actorScrollView;
        private List<VisualElement> actorItems = new List<VisualElement>();
        private Label actorCountLabel;
        private const string PendingPlayProjectKey = Loader.PendingPlayProjectKey;

        [InitializeOnLoadMethod]
        private static void InitializePendingPlayGeneration()
        {
            EditorApplication.update -= ContinuePendingPlayGeneration;
            EditorApplication.update += ContinuePendingPlayGeneration;
        }

        private static void ContinuePendingPlayGeneration()
        {
            string projectGuid = SessionState.GetString(PendingPlayProjectKey, "");
            if (string.IsNullOrEmpty(projectGuid) || EditorApplication.isPlayingOrWillChangePlaymode ||
                EditorApplication.isCompiling || EditorApplication.isUpdating) return;
            SessionState.EraseString(PendingPlayProjectKey);
            var ctx = AssetDatabase.LoadAssetAtPath<EditorContext>(GameRuleLayoutManager.ContextPath);
            if (ctx?.currentProject == null ||
                AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(ctx.currentProject)) != projectGuid) return;
            try
            {
                // Persist the request across any domain reload caused by cancelling Play.
                SessionState.SetBool("GameRule_AutoPlayAfterGenerate", true);
                GameRuleLayoutManager.GetOrCreateController(ctx).GenerateScene();
            }
            catch (System.Exception ex)
            {
                Loader.CancelAutomaticPlay();
                Debug.LogError($"Failed to generate scene before Play: {ex.Message}");
            }
        }

        [MenuItem("GameRule/GameRule Studio Setup", priority = 50)]
        public static void OpenEditor()
        {
            GameRuleLayoutManager.OpenLayout();
        }

        public void Init(EditorContext editorContext, ProjectController projectController)
        {
            UnsubscribeEvents();
            context = editorContext;
            controller = projectController;
            SubscribeEvents();
            BuildUI();
        }

        /// <summary>
        /// Called by Unity after domain reload (Play mode, recompile).
        /// Re-acquires the shared EditorContext and ProjectController.
        /// </summary>
        private void OnEnable()
        {
            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;

            // Re-acquire context after domain reload
            if (context == null)
            {
                context = AssetDatabase.LoadAssetAtPath<EditorContext>(GameRuleLayoutManager.ContextPath);
            }
            // Use the shared controller — never create a private one
            if (context != null && controller == null)
            {
                controller = GameRuleLayoutManager.GetOrCreateController(context);
            }
            if (context != null)
            {
                SubscribeEvents();
                BuildUI();
            }
        }

        private void OnDisable()
        {
            EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
            UnsubscribeEvents();
            // Don't disable the shared controller — other windows may still use it
        }

        private void OnPlayModeStateChanged(PlayModeStateChange state)
        {
            // Auto-generate scene before entering Play mode
            if (state == PlayModeStateChange.ExitingEditMode)
            {
                bool resumingGeneratedPlay = SessionState.GetBool(Loader.ResumingPlayKey, false);
                SessionState.EraseBool(Loader.ResumingPlayKey);
                if (context?.currentProject != null && controller != null)
                {
                    // Apply the project soundtrack even when the existing scene can be
                    // reused and no regeneration is necessary.
                    controller.SyncSoundTrackToScene(false);

                    // Object presence alone cannot detect edited rules or initial values.
                    // Reuse only the scene generated from this exact runtime descriptor.
                    var currentScene = EditorSceneManager.GetActiveScene();
                    // Unity can clear the name of an unsaved scene when scripts reload.
                    var managerObject = GameObject.Find("GameManager");
                    var generatedManager = managerObject != null ? managerObject.GetComponent<GameManager>() : null;
                    string projectName = context.currentProject.projectName;
                    bool sceneAlreadyGenerated = generatedManager != null
                        && (currentScene.name == projectName ||
                            (string.IsNullOrEmpty(currentScene.name) && generatedManager.GameName == projectName))
                        && AllActorsPresentInScene()
                        && controller.MatchesGeneratedScene();

                    if (sceneAlreadyGenerated)
                    {
                        // Scene already matches — just play, no regeneration needed
                        return;
                    }

                    if (resumingGeneratedPlay)
                    {
                        Loader.CancelAutomaticPlay();
                        EditorApplication.isPlaying = false;
                        Debug.LogError("Cannot start Play: the generated GameRule scene is incomplete or no longer matches the project. Automatic regeneration was stopped to avoid a compilation loop.");
                        return;
                    }

                    // Cancel Play mode — we need to generate + compile first
                    SessionState.SetString(PendingPlayProjectKey,
                        AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(context.currentProject)));
                    EditorApplication.isPlaying = false;
                }
            }
            // Rebuild UI when returning to edit mode
            if (state == PlayModeStateChange.EnteredEditMode)
            {
                if (context != null)
                    BuildUI();
            }
        }

        private void OnDestroy()
        {
            UnsubscribeEvents();
            // Don't disable the shared controller here
        }

        private void SubscribeEvents()
        {
            if (context == null) return;
            context.OnProjectLoaded += Rebuild;
            context.OnProjectChanged += RefreshList;
            context.OnActorListChanged += RefreshList;
            context.OnActorSelected += OnActorSelected;
        }

        private void UnsubscribeEvents()
        {
            if (context == null) return;
            context.OnProjectLoaded -= Rebuild;
            context.OnProjectChanged -= RefreshList;
            context.OnActorListChanged -= RefreshList;
            context.OnActorSelected -= OnActorSelected;
        }

        // ──────────────────────────────────
        //  UI BUILDING
        // ──────────────────────────────────
        private void BuildUI()
        {
            var root = rootVisualElement;
            root.Clear();
            GameRuleTheme.Configure(root, BuildUI);
            root.AddToClassList("hierarchy-root");

            var styleSheet = AssetDatabase.LoadAssetAtPath<StyleSheet>(
                "Assets/Editor/GameRuleEditor/UI/USS/Common.uss");
            if (styleSheet != null) root.styleSheets.Add(styleSheet);

            // No project loaded → show start dialog
            if (context == null || context.currentProject == null)
            {
                DrawNoProject(root);
                return;
            }

            root.style.flexGrow = 1;
            root.style.backgroundColor = GameRuleTheme.Background;

            //BuildHeader(root);
            BuildContent(root);
        }

        // ── Header ────────────
        private void BuildHeader(VisualElement root)
        {
            var header = new VisualElement();
            header.style.minHeight = 30;
            header.style.flexShrink = 0;
            header.style.backgroundColor = GameRuleTheme.InsetSurface;
            header.style.borderBottomWidth = 1;
            header.style.borderBottomColor = GameRuleTheme.Border;
            header.style.justifyContent = Justify.Center;
            header.style.paddingLeft = 8;
            header.style.flexDirection = FlexDirection.Row;
            header.style.flexWrap = Wrap.Wrap;
            header.style.alignItems = Align.Center;

            var projectMenu = new ToolbarMenu();
            projectMenu.text = "Project Actions";
            GameRuleTopMenuActions.PopulateProjectMenu(projectMenu.menu);
            var jsonMenu = new ToolbarMenu { text = "JSON Actions" };
            GameRuleTopMenuActions.PopulateJsonMenu(jsonMenu.menu);

            projectMenu.style.unityTextAlign = TextAnchor.MiddleLeft;
            projectMenu.style.overflow = Overflow.Hidden;
            projectMenu.style.textOverflow = TextOverflow.Ellipsis;
            projectMenu.style.fontSize = 11;
            projectMenu.style.color = GameRuleTheme.MutedText;
            projectMenu.style.maxWidth = 220;
            projectMenu.style.marginRight = 8;
            projectMenu.style.backgroundColor = Color.clear;

            projectMenu.style.borderTopWidth = 0;
            projectMenu.style.borderBottomWidth = 0;
            projectMenu.style.borderLeftWidth = 0;
            projectMenu.style.borderRightWidth = 0;
   /*         
            var label = new Label("Cast");
            label.style.unityFontStyleAndWeight = FontStyle.Bold;
            label.style.fontSize = 12;
            label.style.color = GameRuleTheme.Text;
            header.Add(label);
            */
/*            
            Texture2D iconoGuardar = EditorGUIUtility.IconContent("d_SaveAs").image as Texture2D;
            var saveBtn = new ToolbarButton(OnSaveProject) { text = "" };
            saveBtn.style.fontSize = 11;
            saveBtn.style.marginLeft = 6;
            saveBtn.style.backgroundImage = iconoGuardar;
*/
            header.Add(projectMenu);
            header.Add(jsonMenu);
//            header.Add(saveBtn);
            root.Add(header);
        }

        private void OnNewProject() => GameRuleTopMenuActions.NewProject();
        private void OnOpenProject() => GameRuleTopMenuActions.OpenProject();
        private void OnImportJson() => GameRuleTopMenuActions.ImportJson();
        private void OnExportJson() => GameRuleTopMenuActions.ExportJson();
        private void OnCloseProject() => GameRuleTopMenuActions.CloseProject();
        private void OnSaveProject() => GameRuleTopMenuActions.SaveProject();

        // ── Content (actor list) ────────
        private void BuildContent(VisualElement root)
        {
            var scrollView = new ScrollView(ScrollViewMode.VerticalAndHorizontal);
            actorScrollView = scrollView;
            scrollView.style.flexGrow = 1;
            scrollView.style.backgroundColor = GameRuleTheme.Background;
            scrollView.horizontalScrollerVisibility = ScrollerVisibility.Auto;
            scrollView.contentContainer.style.flexGrow = 1;

            actorListContainer = new VisualElement();
            actorListContainer.style.flexShrink = 0;
            actorListContainer.style.paddingTop = 4;
            actorListContainer.style.paddingBottom = 4;
            actorListContainer.style.paddingLeft = 4;
            actorListContainer.style.paddingRight = 4;
            scrollView.Add(actorListContainer);

            root.Add(scrollView);
            scrollView.contentViewport.RegisterCallback<GeometryChangedEvent>(_ => UpdateActorListWidth());

            RefreshList();
        }


        // ──────────────────────────────────
        //  ACTOR LIST RENDERING
        // ──────────────────────────────────
        private void RefreshList()
        {
            if (actorListContainer == null) return;

            actorListContainer.Clear();
            actorItems.Clear();

            // Parent item: project node with Scene Settings action.
            var projectItem = CreateProjectRootItem();
            actorListContainer.Add(projectItem);

            if (context?.currentProject?.actors == null || context.currentProject.actors.Count == 0)
            {
                var empty = new Label("No actors in project");
                empty.AddToClassList("text-muted");
                empty.style.unityTextAlign = TextAnchor.MiddleCenter;
                empty.style.marginTop = 30;
                empty.style.marginLeft = 20;
                actorListContainer.Add(empty);
            }
            else
            {
                for (int i = 0; i < context.currentProject.actors.Count; i++)
                {
                    int index = i;
                    var actor = context.currentProject.actors[i];
                    var item = CreateActorItem(actor, index);
                    actorListContainer.Add(item);
                    actorItems.Add(item);
                }
            }

            

            
            var addActorBtn = new Button(OnAddActor);
            addActorBtn.text = "+ Add Actor";
            addActorBtn.AddToClassList("button-primary");
            addActorBtn.style.marginTop = 10;
            addActorBtn.style.marginBottom = 10;
            addActorBtn.style.marginLeft = 20;
            actorListContainer.Add(addActorBtn);

            if (context.selectedActorIndex >= 0 && context.selectedActorIndex < actorItems.Count)
                HighlightItem(context.selectedActorIndex);

            actorListContainer.schedule.Execute(UpdateActorListWidth);

        }

        private void UpdateActorListWidth()
        {
            if (actorListContainer?.panel == null || actorScrollView == null) return;

            float width = actorScrollView.contentViewport.layout.width;
            foreach (var row in actorListContainer.Children())
            {
                var label = row.Q<Label>(className: "cast-item-name");
                if (label == null) continue;
                float textWidth = label.MeasureTextSize(label.text, 0, VisualElement.MeasureMode.Undefined,
                    0, VisualElement.MeasureMode.Undefined).x;
                var rowStyle = row.resolvedStyle;
                var labelStyle = label.resolvedStyle;
                float rowWidth = textWidth + labelStyle.paddingLeft + labelStyle.paddingRight
                    + labelStyle.marginLeft + labelStyle.marginRight
                    + rowStyle.paddingLeft + rowStyle.paddingRight
                    + rowStyle.marginLeft + rowStyle.marginRight;
                foreach (var child in row.Children())
                    if (child != label)
                        rowWidth += child.layout.width + child.resolvedStyle.marginLeft + child.resolvedStyle.marginRight;
                width = Mathf.Max(width, Mathf.Ceil(rowWidth
                    + actorListContainer.resolvedStyle.paddingLeft + actorListContainer.resolvedStyle.paddingRight));
            }
            actorListContainer.style.minWidth = width;
        }

        private VisualElement CreateProjectRootItem()
        {
            var item = new VisualElement();
            item.AddToClassList("actor-list-item");
            item.style.flexDirection = FlexDirection.Row;
            item.style.alignItems = Align.Center;
            item.style.height = 20;
            item.style.paddingLeft = 8;
            item.style.paddingRight = 4;
            item.style.marginLeft = 2;
            item.style.marginRight = 2;
            item.style.marginTop = 0;
            item.style.marginBottom = 2;
            item.style.borderTopLeftRadius = 4;
            item.style.borderTopRightRadius = 4;
            item.style.borderBottomLeftRadius = 4;
            item.style.borderBottomRightRadius = 4;

            item.RegisterCallback<MouseDownEvent>(evt =>
            {
                if (evt.button == 0)
                {
                    GameRuleSceneWindow.EnsureVisible(context, controller);
                }
            });

            var icon = new Image();
            icon.image = EditorGUIUtility.IconContent("SceneAsset Icon").image;
            icon.style.width = 16;
            icon.style.height = 16;
            icon.style.flexShrink = 0;
            icon.style.marginRight = 4;
            icon.tintColor = GameRuleTheme.IconTint;
            item.Add(icon);

            var nameLabel = new Label(context?.currentProject?.projectName ?? "No Project");
            nameLabel.AddToClassList("cast-item-name");
            nameLabel.style.flexGrow = 1;
            nameLabel.style.flexShrink = 0;
            nameLabel.style.fontSize = 11;
            nameLabel.style.unityFontStyleAndWeight = FontStyle.Bold;
            nameLabel.style.overflow = Overflow.Hidden;
            nameLabel.style.textOverflow = TextOverflow.Ellipsis;
            nameLabel.style.whiteSpace = WhiteSpace.NoWrap;
            item.Add(nameLabel);

            return item;
        }

        private VisualElement CreateActorItem(ActorJson actor, int index)
        {
            var item = new VisualElement();
            item.AddToClassList("actor-list-item");
            item.style.flexDirection = FlexDirection.Row;
            item.style.alignItems = Align.Center;
            item.style.height = 18;
            item.style.paddingLeft = 24;
            item.style.paddingRight = 4;
            item.style.marginLeft = 2;
            item.style.marginRight = 2;
            item.style.marginTop = 0;
            item.style.marginBottom = 0;
            item.style.borderTopLeftRadius = 4;
            item.style.borderTopRightRadius = 4;
            item.style.borderBottomLeftRadius = 4;
            item.style.borderBottomRightRadius = 4;

            // Apply opacity based on active state
            UpdateItemOpacity(item, actor);

            item.RegisterCallback<PointerDownEvent>(evt => OnActorDragStart(evt, item, index));
            item.RegisterCallback<PointerMoveEvent>(evt => OnActorDragMove(evt, item));
            item.RegisterCallback<PointerUpEvent>(evt => OnActorDragEnd(evt, item, index));
            item.RegisterCallback<PointerCaptureOutEvent>(evt => OnActorDragEnd(evt, item, index));

            // Icon placeholder (box)
            var icon = new Image();
            icon.image = EditorGUIUtility.IconContent("Prefab Icon").image;
            icon.style.width = 16;
            icon.style.height = 16;
            icon.style.flexShrink = 0;
            icon.style.marginRight = 4;
              
            Color iconColor = GameRuleTheme.PrefabIconTint;
            if (!string.IsNullOrEmpty(actor.IconColorHex) && UnityEngine.ColorUtility.TryParseHtmlString(actor.IconColorHex, out iconColor)) {
            icon.tintColor = iconColor;
            } else {
            icon.tintColor = GameRuleTheme.PrefabIconTint;
            }
            item.Add(icon);
            
            var nameLabel = new Label(actor.ActorName ?? "Unnamed");
            nameLabel.AddToClassList("cast-item-name");
            nameLabel.style.flexGrow = 1;
            nameLabel.style.flexShrink = 0;
            nameLabel.style.fontSize = 11;
            nameLabel.style.overflow = Overflow.Hidden;
            nameLabel.style.textOverflow = TextOverflow.Ellipsis;
            nameLabel.style.whiteSpace = WhiteSpace.NoWrap;
            item.Add(nameLabel);

            // Click → select actor
            item.RegisterCallback<MouseDownEvent>(evt =>
            {
                if (evt.button == 0) // Left click
                {
                    context.SelectActor(index);
                    HandleActorLeftClick(index, item, nameLabel);
                }
                else if (evt.button == 1) // Right click
                {
                    context.SelectActor(index);
                    ShowActorContextMenu(index, item, nameLabel);
                }
            });

            if (pendingInlineRenameActorIndex == index)
            {
                pendingInlineRenameActorIndex = -1;
                item.schedule.Execute(() => BeginInlineRename(item, nameLabel, index));
            }

            return item;
        }

        private void BeginInlineRename(VisualElement item, Label nameLabel, int actorIndex)
        {
            if (context?.currentProject?.actors == null) return;
            if (actorIndex < 0 || actorIndex >= context.currentProject.actors.Count) return;
            if (item.Q<TextField>() != null) return;

            var actor = context.currentProject.actors[actorIndex];
            string oldName = actor.ActorName ?? "Unnamed";

            var renameField = new TextField
            {
                value = oldName
            };
            renameField.style.flexGrow = 1;
            renameField.style.fontSize = 11;
            renameField.style.height = 14;
            renameField.style.marginRight = 2;
            renameField.style.marginTop = 0;
            renameField.style.marginBottom = 0;
            renameField.style.paddingTop = 0;
            renameField.style.paddingBottom = 0;
            renameField.style.borderTopWidth = 0;
            renameField.style.borderBottomWidth = 0;
            renameField.style.borderLeftWidth = 0;
            renameField.style.borderRightWidth = 0;
            renameField.style.paddingLeft = 0;
            renameField.style.paddingRight = 0;
            renameField.style.backgroundColor = Color.clear;
            renameField.style.alignSelf = Align.Center;

            int labelIndex = item.IndexOf(nameLabel);
            if (labelIndex < 0) return;

            var renameGroup = new VisualElement();
            renameGroup.style.flexGrow = 1;
            renameGroup.style.flexShrink = 1;
            var nameError = GameRuleTheme.CreateNameError();
            renameGroup.Add(renameField);
            renameGroup.Add(nameError);
            item.style.height = StyleKeyword.Auto;
            item.style.minHeight = 18;
            item.Remove(nameLabel);
            item.Insert(labelIndex, renameGroup);

            var textInput = renameField.Q(TextField.textInputUssName);
            if (textInput != null)
            {
                textInput.style.backgroundColor = GameRuleTheme.Background;
                textInput.style.color = GameRuleTheme.Text;
                textInput.style.borderTopWidth = 1;
                textInput.style.borderBottomWidth = 1;
                textInput.style.borderLeftWidth = 1;
                textInput.style.borderRightWidth = 1;
                textInput.style.borderTopColor = GameRuleTheme.AccentText;
                textInput.style.borderBottomColor = GameRuleTheme.AccentText;
                textInput.style.borderLeftColor = GameRuleTheme.AccentText;
                textInput.style.borderRightColor = GameRuleTheme.AccentText;
                textInput.style.borderTopLeftRadius = 3;
                textInput.style.borderTopRightRadius = 3;
                textInput.style.borderBottomLeftRadius = 3;
                textInput.style.borderBottomRightRadius = 3;
                textInput.style.paddingLeft = 4;
                textInput.style.paddingRight = 4;
                textInput.style.paddingTop = 0;
                textInput.style.paddingBottom = 0;
                textInput.style.marginTop = 0;
                textInput.style.marginBottom = 0;
                textInput.style.unityTextAlign = TextAnchor.MiddleLeft;
                textInput.style.height = 14;
            }

            renameField.schedule.Execute(() =>
            {
                renameField.Focus();
                renameField.SelectAll();
            });

            bool isCommitted = false;

            void FinishRename(bool commit)
            {
                if (isCommitted) return;

                if (commit)
                {
                    string requestedName = renameField.value?.Trim();
                    string error = GameRuleProject.ActorNameError(requestedName, context.currentProject.actors, actor);
                    GameRuleTheme.ShowNameError(nameError, error);
                    if (error != null)
                    {
                        return;
                    }

                    if (requestedName != oldName)
                    {
                        // Refresh callbacks can dispatch FocusOut while this finishes.
                        isCommitted = true;
                        controller.RenameActor(actorIndex, requestedName);
                    }
                }

                isCommitted = true;
                RefreshList();
                context.SelectActor(actorIndex);
            }

            renameField.RegisterCallback<FocusOutEvent>(_ => FinishRename(true));
            renameField.RegisterCallback<KeyDownEvent>(keyEvt =>
            {
                if (keyEvt.keyCode == KeyCode.Return || keyEvt.keyCode == KeyCode.KeypadEnter)
                {
                    FinishRename(true);
                    keyEvt.StopPropagation();
                }
                else if (keyEvt.keyCode == KeyCode.Escape)
                {
                    FinishRename(false);
                    keyEvt.StopPropagation();
                }
            });
        }

        private void HandleActorLeftClick(int actorIndex, VisualElement actorItem, Label actorNameLabel)
        {
            const double clickWindowSeconds = 0.35;
            double now = EditorApplication.timeSinceStartup;

            if (sequentialClickActorIndex == actorIndex && (now - lastLeftClickTime) <= clickWindowSeconds)
            {
                sequentialLeftClickCount++;
            }
            else
            {
                sequentialClickActorIndex = actorIndex;
                sequentialLeftClickCount = 1;
            }

            lastLeftClickTime = now;

            if (sequentialLeftClickCount == 2)
            {
                FrameActorInScene(actorIndex);
            }
            else if (sequentialLeftClickCount >= 3)
            {
                BeginInlineRename(actorItem, actorNameLabel, actorIndex);
                sequentialClickActorIndex = -1;
                sequentialLeftClickCount = 0;
                lastLeftClickTime = 0;
            }
        }

        private void FrameActorInScene(int actorIndex)
        {
            var go = FindActorGameObject(actorIndex);
            if (go == null) return;

            Selection.activeGameObject = go;
            SceneView.FrameLastActiveSceneView();
            EditorGUIUtility.PingObject(go);
        }

        /// <summary>
        /// True when every actor in the project has a matching GameObject in the open scene.
        /// A false result means the scene is stale (e.g. an actor was added) and must be regenerated.
        /// </summary>
        private bool AllActorsPresentInScene()
        {
            var actors = context?.currentProject?.actors;
            if (actors == null) return true;

            for (int i = 0; i < actors.Count; i++)
            {
                var obj = FindActorGameObject(i);
                if (obj == null || !obj.GetComponents<MonoBehaviour>().Any(component =>
                    component != null && component is IGameRuleActor && component.GetType().Name == actors[i].ActorName))
                    return false;
            }
            return true;
        }

        private GameObject FindActorGameObject(int actorIndex)
        {
            if (context?.currentProject?.actors == null) return null;
            if (actorIndex < 0 || actorIndex >= context.currentProject.actors.Count) return null;

            var actorName = context.currentProject.actors[actorIndex].ActorName;
            return EditorSceneManager.GetActiveScene().GetRootGameObjects()
                .FirstOrDefault(g => g.name == actorName);
        }

        private void UpdateItemOpacity(VisualElement item, ActorJson actor)
        {
            item.style.opacity = actor.Active ? 1f : 0.5f;
        }

        private void ShowActorContextMenu(int actorIndex, VisualElement actorItem = null, Label actorNameLabel = null)
        {
            var actor = context.currentProject.actors[actorIndex];
            var menu = new GenericMenu();

            menu.AddItem(new GUIContent("Properties"), false, () =>
            {
                context.SelectActor(actorIndex);
                GameRulePropertiesWindow.EnsureVisible(context, controller);
            });

            menu.AddItem(new GUIContent("Rules"), false, () =>
            {
                context.SelectActor(actorIndex);
                GameRuleRulesWindow.EnsureVisible(context, controller);
            });

            menu.AddSeparator("");

            menu.AddItem(new GUIContent("Duplicate"), false, () =>
            {
                controller.DuplicateActor(actorIndex);
            });

            menu.AddItem(new GUIContent("Rename"), false, () =>
            {
                if (actorItem != null && actorNameLabel != null)
                {
                    BeginInlineRename(actorItem, actorNameLabel, actorIndex);
                }
                else
                {
                    pendingInlineRenameActorIndex = actorIndex;
                    RefreshList();
                }
            });

            menu.AddSeparator("");

            menu.AddItem(new GUIContent("Delete"), false, () =>
            {
                if (EditorUtility.DisplayDialog(
                    "Delete Actor",
                    $"Are you sure you want to delete '{actor.ActorName}'?",
                    "Delete", "Cancel"))
                {
                    controller.RemoveActor(actorIndex);
                }
            });

            menu.ShowAsContext();
        }

        // ──────────────────────────────────
        //  SELECTION HIGHLIGHT
        // ──────────────────────────────────

        // ──────────────────────────────────
        // DRAG AND DROP REORDERING
        // ──────────────────────────────────
        
        private bool isDraggingActor = false;
        private Vector2 dragStartPos;
        private VisualElement draggedItem;
        private int draggedIndex = -1;
        private int pendingInlineRenameActorIndex = -1;
        private int sequentialClickActorIndex = -1;
        private int sequentialLeftClickCount = 0;
        private double lastLeftClickTime = 0;

        private void OnActorDragStart(PointerDownEvent evt, VisualElement item, int index)
        {
            // Do not begin drag on multi-click: double/triple click are reserved for frame/rename.
            if (evt.clickCount > 1 || evt.pressedButtons != 1) return;
            if (evt.button != 0) return; 
            isDraggingActor = true;
            dragStartPos = evt.position;
            draggedItem = item;
            draggedIndex = index;
            item.CapturePointer(evt.pointerId);
            evt.StopPropagation();
        }

        private void OnActorDragMove(PointerMoveEvent evt, VisualElement item)
        {            
            if (!isDraggingActor || item != draggedItem) return;

            

            float diffY = evt.position.y - dragStartPos.y;
            if (UnityEngine.Mathf.Abs(diffY) > 5f)
            {
                item.style.translate = new Translate(0f, diffY, 0f);
            }
        }   

        private void OnActorDragEnd(EventBase evt, VisualElement item, int index)
        {
            if (!isDraggingActor || item != draggedItem) return;
            
            IPointerEvent pointerEvt = evt as IPointerEvent;
            if (pointerEvt != null)
                item.ReleasePointer(pointerEvt.pointerId);
            
            isDraggingActor = false;
            draggedItem = null;
            // Ensure visual offset from drag preview is cleared.
            item.style.translate = new Translate(0f, 0f, 0f);

            if (pointerEvt == null) return;
            
            float diffY = pointerEvt.position.y - dragStartPos.y;
            if (UnityEngine.Mathf.Abs(diffY) > 15f) 
            {
                int newIndex = draggedIndex + UnityEngine.Mathf.RoundToInt(diffY / 28f);
                newIndex = UnityEngine.Mathf.Clamp(newIndex, 0, context.currentProject.actors.Count - 1);
                
                if (newIndex != draggedIndex)
                {
                    var actorList = context.currentProject.actors;
                    var actorToMove = actorList[draggedIndex];
                    actorList.RemoveAt(draggedIndex);
                    actorList.Insert(newIndex, actorToMove);
                    
                    UnityEditor.EditorUtility.SetDirty(context.currentProject);
                    
                    if (context.selectedActorIndex == draggedIndex)
                        context.SelectActor(newIndex);
                    else if (draggedIndex < context.selectedActorIndex && newIndex >= context.selectedActorIndex)
                        context.SelectActor(context.selectedActorIndex - 1);
                    else if (draggedIndex > context.selectedActorIndex && newIndex <= context.selectedActorIndex)
                        context.SelectActor(context.selectedActorIndex + 1);

                    RefreshList();
                }
            }
            evt.StopPropagation();
        }
        
        private void OnActorSelected(int index)
        {
            for (int i = 0; i < actorItems.Count; i++)
            actorItems[i].RemoveFromClassList("actor-list-item--selected");

            if (index >= 0 && index < actorItems.Count)
            {
            HighlightItem(index);
            
            // Select in scene if exists (including inactive objects)
            if (context?.currentProject?.actors != null && index < context.currentProject.actors.Count)
            {
                var go = FindActorGameObject(index);
                
                if (go != null)
                {
                Selection.activeGameObject = go;
                EditorGUIUtility.PingObject(go);
                }
            }
            }
        }

        private void HighlightItem(int index)
        {
            if (index >= 0 && index < actorItems.Count)
                actorItems[index].AddToClassList("actor-list-item--selected");
        }



        // ──────────────────────────────────
        //  PROJECT ACTIONS
        // ──────────────────────────────────
        private void OnAddActor()
        {
            if (context?.currentProject == null) return;

            string actorName = "NewActor";
            int counter = 1;
            while (context.currentProject.actors.Exists(a => a.ActorName == actorName))
            {
                actorName = $"NewActor_{counter}";
                counter++;
            }
            controller.AddActor(actorName);
        }

        private void Rebuild()
        {
            BuildUI();
        }

        // ──────────────────────────────────
        //  NO-PROJECT SCREEN (modal trigger)
        // ──────────────────────────────────
        private void DrawNoProject(VisualElement root)
        {
            root.style.flexGrow = 1;
            root.style.justifyContent = Justify.Center;
            root.style.alignItems = Align.Center;
            root.style.backgroundColor = GameRuleTheme.Background;

            var title = new Label("GameRule Editor");
            title.style.fontSize = 18;
            title.style.unityFontStyleAndWeight = FontStyle.Bold;
            title.style.color = GameRuleTheme.AccentText;
            title.style.marginBottom = 8;
            root.Add(title);

            var subtitle = new Label("No project loaded");
            subtitle.style.fontSize = 12;
            subtitle.style.color = GameRuleTheme.MutedText;
            subtitle.style.marginBottom = 20;
            root.Add(subtitle);

            var btnRow = new VisualElement();
            btnRow.style.flexDirection = FlexDirection.Row;

            var btnNew = new Button(OnNewProject) { text = "New Project" };
            btnNew.AddToClassList("button-primary");
            btnNew.style.marginRight = 6;
            btnRow.Add(btnNew);

            var btnOpen = new Button(OnOpenProject) { text = "Open Project" };
            btnRow.Add(btnOpen);

            root.Add(btnRow);
        }
    }
}


