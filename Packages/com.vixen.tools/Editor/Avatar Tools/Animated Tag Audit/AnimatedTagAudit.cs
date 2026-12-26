#if UNITY_EDITOR && VRC_SDK_VRCSDK3 && !UDON
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace VixenTools.Editor
{
    public class AnimatedTagAudit : EditorWindow
    {
        public const string MenuPath = "VixenTools/Avatars/Animated Tag Audit";
        private const string USS_PATH = "Packages/com.vixencreations.vixens-toolbox/Editor/UiStyles/AnimatedTagAuditStyles.uss";

        private enum Tab { Tags, ToggleCost, CodeCost }

        private GameObject _target;
        private TagScanResult _result;
        private Tab _tab = Tab.Tags;
        private bool _onlyFlagged;
        private readonly HashSet<TagEntry> _ticked = new HashSet<TagEntry>();
        private MaterialAudit _costMaterial;
        private TagCostResult _cost;
        private List<TagCostResult> _allCosts;
        private VisualElement _body;
        private Button _clearButton;

        [MenuItem(MenuPath, priority = 45)]
        public static void ShowWindow()
        {
            var window = GetWindow<AnimatedTagAudit>("Animated Tag Audit");
            window.minSize = new Vector2(560, 640);
        }

        public static void Open(GameObject avatar)
        {
            var window = GetWindow<AnimatedTagAudit>("Animated Tag Audit");
            window.minSize = new Vector2(560, 640);
            window._target = avatar;
            window.Scan();
        }

        public void CreateGUI()
        {
            var root = rootVisualElement;
            root.AddToClassList("ata-root");
            var sheet = AssetDatabase.LoadAssetAtPath<StyleSheet>(USS_PATH);
            if (sheet != null) root.styleSheets.Add(sheet);

            var header = new VisualElement();
            header.AddToClassList("ata-header");
            var title = new Label("ANIMATED TAG AUDIT");
            title.AddToClassList("ata-header-title");
            var subtitle = new Label("The shader code your toggles keep in locked materials, which every player loads with your avatar.");
            subtitle.AddToClassList("ata-header-subtitle");
            header.Add(title);
            header.Add(subtitle);
            root.Add(header);

            var targetField = new ObjectField("Avatar")
            {
                objectType = typeof(GameObject),
                allowSceneObjects = true,
                value = _target,
                tooltip = "The avatar to check: the object with the VRChat Avatar Descriptor. Other avatars in your open scenes are read too, because they can share its materials."
            };
            targetField.AddToClassList("ata-target");
            targetField.RegisterValueChangedCallback(e => _target = e.newValue as GameObject);
            root.Add(targetField);

            var scan = new Button(Scan) { text = "Scan Avatar", tooltip = "Reads the avatar's materials, VRCFury toggles and animations. Nothing is changed." };
            scan.AddToClassList("ata-btn-main");
            root.Add(scan);

            var tabs = new VisualElement();
            tabs.AddToClassList("ata-tabs");
            tabs.Add(TabButton("Tags", Tab.Tags, "Every Animated tag on the avatar's locked-shader materials, and what drives it."));
            tabs.Add(TabButton("Toggle Cost", Tab.ToggleCost, "Toggles that change nothing, reach too much, or cost extra animator layers."));
            tabs.Add(TabButton("Code Cost", Tab.CodeCost, "Measures how much shader code each group of tags keeps, on copies of a VixForge material."));
            root.Add(tabs);

            var scroll = new ScrollView();
            scroll.AddToClassList("ata-scroll");
            _body = new VisualElement();
            scroll.Add(_body);
            root.Add(scroll);

            Redraw();
        }

        private Button TabButton(string text, Tab tab, string tip)
        {
            var b = new Button(() => { _tab = tab; Redraw(); }) { text = text, tooltip = tip };
            b.AddToClassList("ata-tab");
            b.userData = tab;
            return b;
        }

        private void Scan()
        {
            if (_target == null)
            {
                EditorUtility.DisplayDialog("Animated Tag Audit", "Pick your avatar first.", "OK");
                return;
            }
            if (_target.GetComponent<VRC.SDK3.Avatars.Components.VRCAvatarDescriptor>() == null)
            {
                EditorUtility.DisplayDialog("Animated Tag Audit", "That object has no VRChat Avatar Descriptor. Pick the avatar's root object.", "OK");
                return;
            }
            _result = AnimatedTagScanner.Scan(_target);
            _ticked.Clear();
            _cost = null;
            _allCosts = null;
            _costMaterial = _result.Materials.FirstOrDefault(m => m.VixForge && m.Tags.Count > 0);
            Redraw();
        }

        private void Redraw()
        {
            if (_body == null) return;
            rootVisualElement.Query<Button>(className: "ata-tab").ForEach(b => b.EnableInClassList("ata-tab-on", (Tab)b.userData == _tab));
            _body.Clear();
            _clearButton = null;
            if (_result == null)
            {
                _body.Add(Hint("Pick your avatar and click Scan Avatar."));
                return;
            }
            _body.Add(Summary());
            if (_tab == Tab.Tags) DrawTags();
            else if (_tab == Tab.ToggleCost) DrawToggleCost();
            else DrawCodeCost();
        }

        private VisualElement Summary()
        {
            var box = new VisualElement();
            box.AddToClassList("ata-summary");
            int mats = _result.Materials.Count;
            box.Add(Text($"{_result.TagCount} Animated tags on {mats} locked-shader material{(mats == 1 ? "" : "s")}. " +
                         $"{_result.UnusedCount} have nothing driving them, {_result.NoOpTagCount} only follow toggles that change nothing."));
            var others = _result.SceneAvatars.Where(a => a != _result.Avatar).Select(a => a.name).ToList();
            if (others.Count > 0) box.Add(Mini($"Also read: {string.Join(", ", others)}. Avatars in closed scenes or prefab files aren't seen."));
            else box.Add(Mini("No other avatars are open. Avatars in closed scenes or prefab files aren't seen."));
            return box;
        }

        private void DrawTags()
        {
            var bar = new VisualElement();
            bar.AddToClassList("ata-row");
            var only = new Toggle("Only problems") { value = _onlyFlagged, tooltip = "Hides tags that a toggle or an animation really uses." };
            only.RegisterValueChangedCallback(e => { _onlyFlagged = e.newValue; Redraw(); });
            bar.Add(only);
            _clearButton = new Button(ClearTicked) { tooltip = "Removes the ticked tags. The locked shader then bakes those values instead of keeping their code. Ctrl+Z puts them back." };
            _clearButton.AddToClassList("ata-btn-fix");
            bar.Add(_clearButton);
            UpdateClearButton();
            _body.Add(bar);

            if (_result.Materials.Count == 0)
            {
                _body.Add(Hint("This avatar has no Poiyomi or VixForge materials, so there are no Animated tags to check."));
                return;
            }

            foreach (var audit in _result.Materials)
            {
                var tags = _onlyFlagged ? audit.Tags.Where(t => t.Flagged).ToList() : audit.Tags;
                if (_onlyFlagged && tags.Count == 0) continue;
                _body.Add(MaterialPanel(audit, tags));
            }
        }

        private VisualElement MaterialPanel(MaterialAudit audit, List<TagEntry> tags)
        {
            var panel = new VisualElement();
            panel.AddToClassList("ata-panel");
            panel.EnableInClassList("ata-panel-warn", tags.Any(t => t.Flagged));

            var head = new VisualElement();
            head.AddToClassList("ata-row");
            var name = new Button(() => EditorGUIUtility.PingObject(audit.Material)) { text = audit.Material.name, tooltip = "Shows the material in the Project window." };
            name.AddToClassList("ata-link");
            head.Add(name);
            head.Add(Chip(audit.Locked ? "Locked" : "Unlocked", audit.Locked ? "Its tag changes take effect when you unlock it and lock it again." : "It's locked when you upload, with the tags it has then."));
            head.Add(Chip(audit.VixForge ? "VixForge" : "Poiyomi / Thry", null));
            panel.Add(head);

            if (audit.Renderers.Count > 0) panel.Add(Mini("On: " + string.Join(", ", audit.Renderers.Select(r => r.name).Distinct())));
            if (audit.Avatars.Count > 1)
            {
                var shared = Mini("Shared with: " + string.Join(", ", audit.Avatars.Where(a => a != _result.Avatar).Select(a => a.name)) + ". A tag you clear changes all of them.");
                shared.AddToClassList("ata-warn-text");
                panel.Add(shared);
            }

            if (tags.Count == 0) panel.Add(Mini("No Animated tags. Every value is baked when it's locked."));
            foreach (var tag in tags) panel.Add(TagRow(tag));

            var blocked = audit.Blocked.Select(d => d.Label).Distinct().ToList();
            if (blocked.Count > 0)
            {
                var info = Mini($"Toggles that can't change this material (it has no tag for them): {string.Join(", ", blocked)}. That's right if you left it out on purpose.");
                info.AddToClassList("ata-info-text");
                panel.Add(info);
            }
            return panel;
        }

        private VisualElement TagRow(TagEntry tag)
        {
            var row = new VisualElement();
            row.AddToClassList("ata-data-row");
            var tick = new Toggle { value = _ticked.Contains(tag), tooltip = "Tick to clear this tag with Clear Ticked Tags." };
            tick.RegisterValueChangedCallback(e =>
            {
                if (e.newValue) _ticked.Add(tag); else _ticked.Remove(tag);
                UpdateClearButton();
            });
            row.Add(tick);

            var prop = new Label(tag.Property + (tag.TagValue == "2" ? " (renamed)" : ""));
            prop.AddToClassList("ata-prop");
            row.Add(prop);

            string status;
            string tip;
            if (tag.Unused)
            {
                status = "Nothing drives it";
                tip = "No toggle or animation on any open avatar changes this property, so the tag keeps its code for nothing.";
            }
            else if (tag.OnlyNoOps)
            {
                status = "Its toggles change nothing";
                tip = "Every toggle that drives it sets the value this material already has.";
            }
            else
            {
                status = string.Join(", ", tag.Drivers.Select(Describe).Distinct());
                tip = "What changes this property in game. Clear the tag only if you don't want those toggles to reach this material.";
            }
            var statusLabel = new Label(status) { tooltip = tip };
            statusLabel.AddToClassList(tag.Flagged ? "ata-status-warn" : "ata-status-ok");
            row.Add(statusLabel);
            return row;
        }

        private string Describe(TagDriver d)
        {
            string where = d.Avatar != null && d.Avatar != _result.Avatar ? $" on {d.Avatar.name}" : "";
            switch (d.Kind)
            {
                case TagDriverKind.Toggle: return d.Label + (d.AffectAllMeshes ? " (all meshes)" : "") + where;
                case TagDriverKind.Clip: return "clip " + d.Label + where;
                default: return d.Label + where;
            }
        }

        private void UpdateClearButton()
        {
            if (_clearButton == null) return;
            _clearButton.text = $"Clear Ticked Tags ({_ticked.Count})";
            _clearButton.SetEnabled(_ticked.Count > 0);
        }

        private void ClearTicked()
        {
            if (_ticked.Count == 0) return;
            var mats = _ticked.Select(t => t.Material).Distinct().ToList();
            var audits = _result.Materials.Where(a => mats.Contains(a.Material)).ToList();
            var avatars = audits.SelectMany(a => a.Avatars).Distinct().Select(a => a.name).ToList();
            bool anyLocked = audits.Any(a => a.Locked);
            bool driven = _ticked.Any(t => !t.Flagged);

            string msg = $"Clear {_ticked.Count} tag{(_ticked.Count == 1 ? "" : "s")} on {mats.Count} material{(mats.Count == 1 ? "" : "s")}?\n\n" +
                         $"These materials are used by: {string.Join(", ", avatars)}.";
            if (driven) msg += "\n\nSome ticked tags are used by a toggle. That toggle stops changing those materials.";
            if (anyLocked) msg += "\n\nSome of them are locked. Unlock them and lock them again to drop the code.";
            msg += "\n\nCtrl+Z puts the tags back.";
            if (!EditorUtility.DisplayDialog("Clear Animated tags", msg, "Clear Tags", "Cancel")) return;

            Undo.RecordObjects(mats.Cast<UnityEngine.Object>().ToArray(), "Clear Animated tags");
            foreach (var tag in _ticked)
            {
                tag.Material.SetOverrideTag(tag.Property + AnimatedTagScanner.AnimatedSuffix, "");
                EditorUtility.SetDirty(tag.Material);
            }
            Scan();
        }

        private void DrawToggleCost()
        {
            _body.Add(Section("Toggles that change nothing",
                "Each one sets a value the materials already have, so it does nothing in game. Its tags still keep shader code. Remove the toggle, then clear its tags."));
            if (_result.NoOps.Count == 0) _body.Add(Mini("None found."));
            foreach (var n in _result.NoOps)
                _body.Add(LintRow($"{n.Driver.Label}", $"sets {n.Driver.Property} to {ValueText(n.Driver)} on {n.Slots} slot{(n.Slots == 1 ? "" : "s")} that already have it", n.Driver.Source, true));

            _body.Add(Section("Toggles set to all meshes",
                "All meshes reaches every renderer on the avatar, hidden ones too, whether its material has the property or not. When only a few have it, pick those renderers instead."));
            if (_result.AllMeshes.Count == 0) _body.Add(Mini("None found."));
            foreach (var a in _result.AllMeshes)
            {
                bool few = a.RenderersWithProperty * 2 <= a.Renderers;
                _body.Add(LintRow($"{a.Driver.Label}: {a.Driver.Property}",
                    $"{a.Renderers} renderers, {a.Bindings} bindings, {a.RenderersWithProperty} have the property", a.Driver.Source, few));
            }

            _body.Add(Section("Properties driven by more than one toggle",
                "VRCFury gives each of these toggles its own animator layer. One radial or one Int toggle for the property needs only one."));
            if (_result.SharedProperties.Count == 0) _body.Add(Mini("None found."));
            foreach (var s in _result.SharedProperties)
                _body.Add(LintRow(s.Property, $"{s.Toggles.Count} layers: {string.Join(", ", s.Toggles)}", null, false));

            _body.Add(Section("Renderers with more than one locked-shader material",
                "A VRCFury toggle picks a renderer, not one material on it, so it reaches every material listed. Only a material's Animated tag can keep it out."));
            if (_result.SharedRenderers.Count == 0) _body.Add(Mini("None found."));
            foreach (var r in _result.SharedRenderers)
                _body.Add(LintRow(r.Renderer.name, $"{string.Join(", ", r.Materials.Select(m => m.name))}. Reached by: {string.Join(", ", r.Toggles)}", r.Renderer, false));
        }

        private static string ValueText(TagDriver d)
        {
            switch (d.ValueType)
            {
                case TagValueType.Color: return d.Color.ToString();
                case TagValueType.Vector:
                case TagValueType.St: return d.Vector.ToString();
                default: return d.Value.ToString("0.###");
            }
        }

        private void DrawCodeCost()
        {
            _body.Add(Section("Shader code each tag group keeps",
                "Copies a VixForge material, locks the copies with and without each group of tags, and compiles them for PC. Your material isn't changed. Each group takes 10 seconds to a minute, and Unity is busy until it's done."));

            if (!TagCodeCost.LockerAvailable) { _body.Add(Hint("This needs the VixForge shaders in the project.")); return; }
            if (!TagCodeCost.CompilerAvailable) { _body.Add(Hint("This needs the Windows editor.")); return; }

            var choices = _result.Materials.Where(m => m.VixForge && m.Tags.Count > 0).ToList();
            if (choices.Count == 0) { _body.Add(Hint("This avatar has no VixForge material with Animated tags.")); return; }
            if (_costMaterial == null || !choices.Contains(_costMaterial)) _costMaterial = choices[0];

            var row = new VisualElement();
            row.AddToClassList("ata-row");
            var pick = new PopupField<MaterialAudit>("Material", choices, _costMaterial, m => $"{m.Material.name} ({m.Tags.Count} tags)", m => $"{m.Material.name} ({m.Tags.Count} tags)")
            {
                tooltip = "The material to measure."
            };
            pick.RegisterValueChangedCallback(e => { _costMaterial = e.newValue; _cost = null; Redraw(); });
            pick.AddToClassList("ata-grow");
            row.Add(pick);
            var groups = TagCodeCost.GroupsFor(_costMaterial).Count;
            var measure = new Button(() => { _cost = TagCodeCost.Measure(_costMaterial); Redraw(); })
            {
                text = "Measure",
                tooltip = $"Makes {groups + 2} copies in {TagCodeCost.CopyFolder}, measures them, then removes them."
            };
            measure.AddToClassList("ata-btn-fix");
            row.Add(measure);
            var all = new Button(() => { _allCosts = TagCodeCost.MeasureAll(choices); Redraw(); })
            {
                text = $"Measure All ({choices.Count})",
                tooltip = "Measures every VixForge material on the avatar with and without its tags, and lists the ones that keep the most code first. Two copies per material. Cancel stops after the material it's on."
            };
            all.AddToClassList("ata-btn-fix");
            row.Add(all);
            _body.Add(row);

            if (_allCosts != null && _allCosts.Count > 0)
            {
                _body.Add(Section("Every material, most kept code first", "What all of a material's tags keep together. Pick a material above and press Measure to see which tags it is."));
                foreach (var c in _allCosts)
                {
                    string detail = c.Kept < 0
                        ? (c.Error ?? "failed")
                        : $"keeps {c.Kept:N0} instructions ({Percent(c.Kept, c.WithAll)}): {c.WithAll:N0} with its tags, {c.WithNone:N0} without";
                    _body.Add(LintRow(c.Material.name, detail, c.Material, c.Kept > 0 && c.Kept * 10 > c.WithAll));
                }
            }

            if (_cost == null || _cost.Material != _costMaterial.Material) return;
            if (_cost.WithAll < 0)
            {
                _body.Add(Hint(_cost.Error ?? "The measurement failed."));
                return;
            }
            _body.Add(LintRow("With all its tags", $"{_cost.WithAll:N0} instructions ({_cost.PassName}, PC)", null, false));
            if (_cost.WithNone >= 0)
                _body.Add(LintRow("With no tags", $"{_cost.WithNone:N0} instructions, {Percent(_cost.WithAll - _cost.WithNone, _cost.WithAll)} less", null, false));
            foreach (var g in _cost.Groups)
            {
                string detail = g.Instructions < 0
                    ? (g.Error ?? "failed")
                    : $"keeps {Math.Max(0, _cost.WithAll - g.Instructions):N0} instructions ({Percent(_cost.WithAll - g.Instructions, _cost.WithAll)}): {string.Join(", ", g.Properties)}";
                _body.Add(LintRow(g.Label, detail, null, g.Instructions >= 0 && _cost.WithAll - g.Instructions > _cost.WithAll / 10));
            }
            _body.Add(Mini("A group's figure is what clearing only that group would save. Groups can share code, so they don't add up to the total."));
        }

        private static string Percent(int part, int whole)
        {
            if (whole <= 0) return "0%";
            return $"{Math.Max(0, part) * 100f / whole:0}%";
        }

        private VisualElement LintRow(string title, string detail, UnityEngine.Object ping, bool warn)
        {
            var row = new VisualElement();
            row.AddToClassList("ata-data-row");
            var t = new Label(title);
            t.AddToClassList("ata-prop");
            row.Add(t);
            var d = new Label(detail);
            d.AddToClassList(warn ? "ata-status-warn" : "ata-status-ok");
            row.Add(d);
            if (ping != null)
            {
                var b = new Button(() => { EditorGUIUtility.PingObject(ping); Selection.activeObject = ping; }) { text = "Show", tooltip = "Selects it in the Hierarchy." };
                b.AddToClassList("ata-btn-small");
                row.Add(b);
            }
            return row;
        }

        private static VisualElement Section(string title, string help)
        {
            var box = new VisualElement();
            box.AddToClassList("ata-section");
            var t = new Label(title);
            t.AddToClassList("ata-section-title");
            box.Add(t);
            box.Add(Mini(help));
            return box;
        }

        private static Label Chip(string text, string tip)
        {
            var l = new Label(text) { tooltip = tip };
            l.AddToClassList("ata-chip");
            return l;
        }

        private static Label Text(string text)
        {
            var l = new Label(text);
            l.AddToClassList("ata-text");
            return l;
        }

        private static Label Mini(string text)
        {
            var l = new Label(text);
            l.AddToClassList("ata-mini");
            return l;
        }

        private static Label Hint(string text)
        {
            var l = new Label(text);
            l.AddToClassList("ata-hint");
            return l;
        }
    }
}
#endif
