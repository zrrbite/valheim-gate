using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace RandomSpawn.Tasks
{
    /// <summary>
    /// The starter tasks' window: IMGUI, toggled by the window key, drawn from rows built once a poll. The mouse is the
    /// game's while it plays, so the window says to open the inventory (Tab) to click a boon; it can be dragged by its title.
    /// </summary>
    internal sealed partial class TaskTracker
    {
        private const int WindowId = 0x52535441;   // "RSTA"
        private const float WindowWidth = 760f;

        private sealed class Row
        {
            public string Group;
            public bool Done;
            public string Title;
            public string How;
            public string Progress;
            public string Reward;
            public Sprite Icon;
        }

        private bool _open;
        private string _chosenBoon;
        private List<Row> _rows;
        private int _doneCount;
        private Rect _windowRect;
        private bool _placed;
        private GUIStyle _text, _small, _header, _button;

        /// <summary>The rows as of now. Cheap: one pass over the table.</summary>
        private void BuildView()
        {
            if (_record == null) return;
            var rows = new List<Row>();
            foreach (var task in TaskTable.Tasks)
            {
                bool done = _record.IsDone(task.Id);
                float progress = done ? task.Count : _live.TryGetValue(task.Id, out float p) ? p : _record.ProgressOf(task.Id);
                rows.Add(new Row
                {
                    Group = task.Group,
                    Done = done,
                    Title = task.Title,
                    How = task.How,
                    Progress = done ? "done" : Number(Mathf.Min(progress, task.Count)) + " / " + Number(task.Count) + task.Unit,
                    Reward = task.Boon ? "a boon: pick 1 of 3" : string.Join(", ", task.Rewards.Select(r => r.ToString()).ToArray()),
                    Icon = task.Rewards.Length > 0 ? TaskBoons.Icon(task.Rewards[0].Item) : null,
                });
            }
            _rows = rows;
            _doneCount = _record.Done.Count;
        }

        private void OnGUI()
        {
            if (!_open || !_active || _rows == null || _record == null) return;
            try
            {
                if (Player.m_localPlayer == null || Menu.IsVisible() || Minimap.IsOpen()) return;
                EnsureStyles();
                if (!_placed)
                {
                    _placed = true;
                    _windowRect = new Rect(Mathf.Max(10f, Screen.width - WindowWidth - 30f), 150f, WindowWidth, 100f);
                }
                _windowRect = GUILayout.Window(WindowId, _windowRect, DrawWindow, "Starter tasks", GUILayout.Width(WindowWidth));
            }
            catch (Exception e)
            {
                LogOnce("window", e);
            }
        }

        private void EnsureStyles()
        {
            if (_text != null) return;
            _text = new GUIStyle(GUI.skin.label) { fontSize = 14, richText = true, wordWrap = true };
            _small = new GUIStyle(_text) { fontSize = 12 };
            _header = new GUIStyle(_text) { fontSize = 15 };
            _button = new GUIStyle(GUI.skin.button) { fontSize = 14, richText = true, wordWrap = true };
        }

        private void DrawWindow(int id)
        {
            try
            {
                DrawContents();
            }
            catch (ExitGUIException)
            {
                throw;   // Unity's own way out of a GUI pass
            }
            catch (Exception e)
            {
                _open = false;   // one fault, one log line, and the window closes rather than throwing every frame
                LogOnce("window-contents", e);
            }
            GUI.DragWindow();
        }

        private void DrawContents()
        {
            GUILayout.Label($"{_doneCount} of {TaskTable.Tasks.Count} done on this world. Small rewards, in your pack or at your feet.", _small);

            DrawBoon();

            foreach (string group in TaskTable.Groups)
            {
                GUILayout.Space(4f);
                GUILayout.Label($"<b><color=#f0c060>{group}</color></b>", _header);
                foreach (var row in _rows.Where(r => r.Group == group))
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label(row.Done ? "<color=#70d070>[x]</color>" : "[ ]", _text, GUILayout.Width(28f));
                    GUILayout.Label(row.Done ? $"<color=#70d070>{row.Title}</color>" : $"<b>{row.Title}</b>", _text, GUILayout.Width(170f));
                    GUILayout.Label($"<color=#c8c8c8>{row.How}</color>", _small, GUILayout.Width(270f));
                    GUILayout.Label(row.Progress, _text, GUILayout.Width(70f));
                    DrawIcon(row.Icon);
                    GUILayout.Label(row.Done ? $"<color=#909090>{row.Reward}</color>" : row.Reward, _small, GUILayout.Width(150f));
                    GUILayout.EndHorizontal();
                }
            }

            GUILayout.Space(6f);
            GUILayout.BeginHorizontal();
            GUILayout.Label($"<color=#a0a0a0>{KeyName} closes this. Open your inventory (Tab) to use the mouse here.</color>", _small);
            if (GUILayout.Button("Close", _button, GUILayout.Width(70f))) _open = false;
            GUILayout.EndHorizontal();
        }

        /// <summary>The raven's boon: the offer to pick from, or the one held.</summary>
        private void DrawBoon()
        {
            if (_record.Offer.Count > 0)
            {
                GUILayout.Space(4f);
                GUILayout.Label("<b><color=#f0c060>The raven offers a boon.</color></b> Choose one, for good on this world " +
                                "(open your inventory with Tab, then click):", _text);
                foreach (string boonId in _record.Offer.ToArray())
                {
                    var boon = TaskBoons.ById(boonId);
                    if (boon == null) continue;
                    // Taken next frame, in Update: changing what is drawn in the middle of a GUI pass upsets its layout.
                    if (GUILayout.Button($"<b>{boon.Name}</b>: {boon.Description}", _button)) _chosenBoon = boonId;
                }
            }
            else if (_record.Boon != null)
            {
                var boon = TaskBoons.ById(_record.Boon);
                if (boon != null) GUILayout.Label($"Your boon on this world: <b>{boon.Name}</b>. {boon.Description}", _text);
            }
        }

        /// <summary>An item icon, 20 px, from its sprite's place in its texture.</summary>
        private static void DrawIcon(Sprite icon)
        {
            Rect rect = GUILayoutUtility.GetRect(20f, 20f, GUILayout.Width(20f), GUILayout.Height(20f));
            if (icon == null || Event.current.type != EventType.Repaint) return;
            var texture = icon.texture;
            if (texture == null || texture.width <= 0 || texture.height <= 0) return;
            Rect r = icon.textureRect;
            GUI.DrawTextureWithTexCoords(rect, texture,
                new Rect(r.x / texture.width, r.y / texture.height, r.width / texture.width, r.height / texture.height));
        }
    }
}
