using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;
using UnityEngine.UIElements;

namespace TControl
{
    internal sealed partial class TControlWindow
    {
        // 绑定键盘模板中的模式、视图和布局命令。
        private void BindKeyboardEditor()
        {
            Bind("operate", () => SetEditing(false));
            Bind("edit", () => SetEditing(true));
            Bind("save", () =>
            {
                PersistLayout(Files.Json(_caps));
                _note = "工作布局已保存";
            });
            Bind("export-layout", () => Save(true));
            Bind("load", () => Load(true));
            Bind("reset", () => Replace(DefaultLayout()));
            Bind("undo", () => History(_undo, _redo));
            Bind("redo", () => History(_redo, _undo));
            Bind("fit", () =>
            {
                _zoom = 1;
                _pan = Vector2.zero;
                ResizeKeyboard();
            });
            Bind("zoom-in", () => ZoomKeyboard(_zoom * 1.2f, _board.contentRect.center));
            Bind("zoom-out", () => ZoomKeyboard(_zoom / 1.2f, _board.contentRect.center));
            Bind("add", () => Add(false));
            Bind("copy", () => Add(true));
            Bind("remove", () => EditLayout(next => next.RemoveAll(IsSelected)));
            Bind("alignX", () => Align(true));
            Bind("alignY", () => Align(false));
            Bind("apply", ApplyCap);
        }

        // 切换键盘模式会释放输入并取消未完成的拖移。
        private void SetEditing(bool editing)
        {
            Stop();
            _editing = editing;
            Show("properties", editing);
            Show("layout-history", editing);
            Show("layout-files", editing);
            Show("selection-count", editing);
            Field<Button>("edit").EnableInClassList("on", editing);
            Field<Button>("operate").EnableInClassList("on", !editing);
            _note = KeyboardHint();
            UpdateEditorFields();
            ResizeKeyboard();
            PaintKeys();
        }

        // 根据模式提供当前可用的操作提示。
        private string KeyboardHint() => _editing ? "布局更改自动保存 · Esc 取消拖动" :
            "点按键帽预览 · 播放模式下向游戏发送输入";

        // 用原子文件替换保存已验证布局。写入失败时保留之前的文件与撤销状态。
        private static void PersistLayout(string layout)
        {
            string temporaryPath = LayoutFile + ".tmp";
            try
            {
                File.WriteAllText(temporaryPath, layout);
                if (File.Exists(LayoutFile))
                {
                    File.Replace(temporaryPath, LayoutFile, null);
                }
                else
                {
                    File.Move(temporaryPath, LayoutFile);
                }
            }
            finally
            {
                File.Delete(temporaryPath);
            }
        }

        // 载入预设、导入和 TQA 整体替换均经过同一提交路径。
        internal void Replace(List<Cap> caps) => CommitLayout(caps);

        // 在副本上编辑，保留选中键帽的稳定 ID。
        private void EditLayout(Action<List<Cap>> edit)
        {
            var next = Files.Layout(Files.Json(_caps));
            edit(next);
            CommitLayout(next);
        }

        // 仅当布局实际变化才写入文件、记录撤销并推进修订号。
        private void CommitLayout(List<Cap> caps, string selectOnly = null)
        {
            string previous = Files.Json(_caps);
            string layout = Files.Json(caps);
            if (previous == layout)
                return;
            Files.ValidateLayout(caps);
            PersistLayout(layout);
            _undo.Push(previous);
            _redo.Clear();
            RefreshLayout(caps, selectOnly);
        }

        // 恢复前一个布局，写入成功后才消费历史。
        private void History(Stack<string> from, Stack<string> to)
        {
            if (from.Count == 0)
                return;
            string layout = from.Peek();
            var next = Files.Layout(layout);
            PersistLayout(layout);
            to.Push(Files.Json(_caps));
            from.Pop();
            RefreshLayout(next);
        }

        // 用新布局替换画布，保留仍存在的选中键。
        private void RefreshLayout(List<Cap> caps, string selectOnly = null)
        {
            Stop();
            var previous = _selected;
            if (selectOnly == null)
            {
                _selection.RemoveWhere(cap => !caps.Any(next => next.Id == cap.Id));
                foreach (Cap cap in caps)
                {
                    Cap old = _selection.FirstOrDefault(item => item.Id == cap.Id);
                    if (old == null)
                        continue;
                    _selection.Remove(old);
                    _selection.Add(cap);
                }
            }
            else
            {
                _selection.Clear();
                _selection.Add(caps.First(cap => cap.Id == selectOnly));
            }
            _caps = caps;
            _revision++;
            _selected = _selection.FirstOrDefault(cap => cap.Id == previous?.Id) ?? _selection.FirstOrDefault();
            RebuildKeys();
            UpdateEditorFields();
            PaintKeys();
        }

        // 选择单键或更新多选的主选中项。
        private void SelectCap(Cap cap, bool preserve = false)
        {
            if (!preserve)
                _selection.Clear();
            _selected = cap;
            if (cap != null)
                _selection.Add(cap);
            UpdateEditorFields();
            PaintKeys();
        }

        // 通过稳定标识判断副本中的键位是否选中。
        private bool IsSelected(Cap cap) => _selection.Any(item => item.Id == cap.Id);

        // 根据选中数量同步属性栏，避免多选时无意只修改一个键。
        private void UpdateEditorFields()
        {
            int count = _selection.Count;
            bool single = count == 1 && _selected != null;
            Field<Label>("selection-count").text = count == 0 ? "未选中" : $"已选 {count} 键";
            var hint = Field<Label>("selection-hint");
            hint.text = count == 0 ? "在画布中选择一个键位，或从按键库添加。" : "已选择多个键位，可删除或对齐。";
            Show("selection-hint", !single);
            Show("key-fields", single);
            Field<Button>("copy").SetEnabled(single);
            Field<Button>("remove").SetEnabled(count > 0);
            Field<Button>("alignX").SetEnabled(count > 1);
            Field<Button>("alignY").SetEnabled(count > 1);
            Field<Button>("undo").SetEnabled(_undo.Count > 0);
            Field<Button>("redo").SetEnabled(_redo.Count > 0);
            if (!single)
                return;
            Field<TextField>("label").SetValueWithoutNotify(_selected.Label);
            Field<TextField>("binding").SetValueWithoutNotify(_selected.Keys);
            Field<DropdownField>("mode").SetValueWithoutNotify(_selected.Mode);
            Field<FloatField>("w").SetValueWithoutNotify(_selected.W);
            Field<FloatField>("h").SetValueWithoutNotify(_selected.H);
            Field<IntegerField>("press").SetValueWithoutNotify(_selected.PressMs);
            Field<IntegerField>("gap").SetValueWithoutNotify(_selected.GapMs);
        }

        // 添加或复制单键，优先放在原键相邻空位，否则追加到布局下方。
        private void Add(bool copy)
        {
            if (copy && _selection.Count != 1)
                return;
            string key = Field<DropdownField>("library").value;
            var cap = copy ? Files.Read<Cap>(Files.Json(_selected)) : new Cap { Keys = key, Label = key };
            cap.Id = Guid.NewGuid().ToString("N");
            if (copy)
                cap.X += cap.W;
            // 复制后若与原布局重叠，换到下方新行。添加时也使用下方空间。
            if ((!copy && _caps.Count > 0) || _caps.Any(other => CapRect(other).Overlaps(CapRect(cap))))
            {
                cap.X = _caps.Min(other => other.X);
                cap.Y = Mathf.Ceil(_caps.Max(other => other.Y + other.H) * 4) / 4;
            }
            var next = new List<Cap>(_caps) { cap };
            CommitLayout(next, cap.Id);
        }

        // 提交检查通过的单键属性，同时保留属性面板中的草稿直到点击应用。
        private void ApplyCap()
        {
            if (_selection.Count != 1)
                return;
            EditLayout(next =>
            {
                var cap = next.First(IsSelected);
                cap.Label = Field<TextField>("label").value;
                var binding = Field<TextField>("binding").value.Split('+');
                cap.Keys = string.Join("+", binding.Select(key => key.Trim()));
                cap.Mode = Field<DropdownField>("mode").value;
                cap.W = Field<FloatField>("w").value;
                cap.H = Field<FloatField>("h").value;
                cap.PressMs = Field<IntegerField>("press").value;
                cap.GapMs = Field<IntegerField>("gap").value;
            });
        }

        // 以选区左边缘或顶边缘对齐，实际变动作为一次编辑提交。
        private void Align(bool horizontal)
        {
            if (_selection.Count < 2)
                return;
            float edge = _selection.Min(cap => horizontal ? cap.X : cap.Y);
            EditLayout(next =>
            {
                foreach (Cap cap in next)
                {
                    if (!IsSelected(cap))
                        continue;
                    if (horizontal)
                    {
                        cap.X = edge;
                    }
                    else
                    {
                        cap.Y = edge;
                    }
                }
            });
        }

        // 返回布局单位中的键帽边界。
        private static Rect CapRect(Cap cap) => new Rect(cap.X, cap.Y, cap.W, cap.H);
    }
}
