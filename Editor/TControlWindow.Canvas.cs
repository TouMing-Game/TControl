using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.Pool;
using UnityEngine.UIElements;

namespace TControl
{
    internal sealed partial class TControlWindow
    {
        // 画布缩放。
        private float _zoom = 1;
        // 画布平移。
        private Vector2 _pan;
        // 正在捕获的键盘指针及启动手势的鼠标键。
        private int _keyPointer = -1;
        // 捕获开始时的鼠标键，防止其他键的抬起误结束手势。
        private int _keyButton;
        // 尚未提交的布局拖移，单位为键宽。
        private Vector2 _dragDelta;
        // 是否已越过拖动阈值。
        private bool _movingKeys;
        // 框选开始时原有的加选集合。
        private readonly HashSet<Cap> _boxBaseline = new();
        // 抓取起点。
        private Vector2 _anchor;
        // 拖动或按住的键帽。
        private Cap _drag;
        // 框选状态与选中键帽。
        private bool _marquee;
        // 布局编辑中共同移动的键帽。
        private readonly HashSet<Cap> _selection = new();
        // 键帽按下时间。
        private readonly Dictionary<Cap, double> _held = new();
        // 每个编号保留独立的操作状态和手感设置。
        private sealed class PadPanel
        {
            // 此手柄正在按住的按钮。
            internal readonly HashSet<string> Buttons = new();
            // 本地摇杆和扳机快照。
            internal readonly float[] Axes = new float[6];
            // 轻触高亮截止时间，单位为编辑器启动后的秒数。
            internal readonly Dictionary<string, double> HighlightUntil = new();
            // 松手后是否保留输入。
            internal bool Locked;
            // 本手柄的摇杆死区。
            internal float DeadZone = .12f;
            // 该编号对应的切换按钮。
            internal Button Selector;
            // 是否有尚未释放的手动输入。
            internal bool Held => Buttons.Count != 0 || Array.Exists(Axes, value => value != 0);

            // 释放输入时保留手柄设置。
            internal void Clear()
            {
                Buttons.Clear();
                HighlightUntil.Clear();
                Array.Clear(Axes, 0, Axes.Length);
            }
        }

        // 切换操作目标不影响其他手柄已锁定的状态。
        private readonly PadPanel[] _localPads = Enumerable
            .Range(1, PadInput.MaxCount)
            .Select(_ => new PadPanel())
            .ToArray();
        // 当前操作或查看的手柄编号。
        private int _padId = 1;
        // 当前选中手柄的手动操作状态。
        private PadPanel LocalPad => _localPads[_padId - 1];
        // 当前笔画。
        private List<Batch> _stroke;
        // 笔画开始秒数。
        private double _began;
        // 分轨指号。
        private int _id;
        // 键盘去重快照。
        private string _last = "";
        // 每个可编辑键帽都有独立的模板实例。
        private readonly Dictionary<Cap, Label> _legends = new();
        // 手柄按钮模板。
        private List<Label> _padKeys;
        // 键帽资源。
        private VisualTreeAsset _keyTemplate;
        // 画布上的单位像素宽度。
        private float _unit;
        // 键盘左上角。
        private Vector2 _origin;
        // 当前中键平移状态。
        private bool _panning;
        // 上一次平移坐标。
        private Vector2 _previous;
        // 当前框选矩形。
        private Rect _bounds;
        // 当前手机画幅。
        private float _aspect;
        // 键盘容器。
        private VisualElement _board;
        // 手机显示区。
        private VisualElement _screen;
        // 分轨预览条。
        private VisualElement _timeline;
        // 当前时间轴长度，单位微秒。
        private long Duration => Math.Max(1, _clip.Batches.LastOrDefault()?.TUs ?? 1);

        // 将模板控件的指针事件转换为局部坐标和捕获生命周期。
        private void Capture(VisualElement target, Action<Vector2, int> down, Action<Vector2> move, Action<Vector2> end)
        {
            int owner = -1;
            Vector2 point = default;
            target.RegisterCallback<PointerDownEvent>(e =>
            {
                // 右键保留给编辑器，外部输入和回放持有控制权期间禁止手动覆盖输入。
                if (owner >= 0 || ExternalInput || _driver.Playing || (e.button != 0 && !(target == _board && e.button == 2)))
                    return;
                owner = e.pointerId;
                target.CapturePointer(owner);
                point = e.localPosition;
                Guard(() => down(point, e.button));
                e.StopPropagation();
            });
            target.RegisterCallback<PointerMoveEvent>(e =>
            {
                if (owner != e.pointerId)
                    return;
                point = e.localPosition;
                Guard(() => move?.Invoke(point));
            });
            target.RegisterCallback<PointerUpEvent>(e =>
            {
                if (owner != e.pointerId)
                    return;
                point = e.localPosition;
                owner = -1;
                target.ReleasePointer(e.pointerId);
                Guard(() => end(point));
            });
            target.RegisterCallback<PointerCaptureOutEvent>(e =>
            {
                if (owner != e.pointerId)
                    return;
                owner = -1;
                Guard(() => end(point));
            });
        }

        // 初始化三个界面。动态键帽仅从 UXML 复制。
        private void SetupViews()
        {
            _board = Field<VisualElement>("board");
            _screen = Field<VisualElement>("screen");
            _timeline = Field<VisualElement>("timeline");
            _keyTemplate = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(Root + "Keycap.uxml");
            Field<VisualElement>("canvas").RegisterCallback<GeometryChangedEvent>(_ => ResizeViews());
            SetupKeyboardGestures();
            RebuildKeys();
            _padKeys = rootVisualElement.Query<Label>(className: "pad-key").ToList();
            foreach (var key in _padKeys)
            {
                string name = key.name;
                if (name is not ("LT" or "RT"))
                    key.userData = Clip.Parse<GamepadButton>(name);
                if (key.ClassListContains("option"))
                {
                    key.RegisterCallback<GeometryChangedEvent>(e =>
                    {
                        // 用实际高度限制四个圆角，保留中段两条直边。
                        float radius = e.newRect.height * .5f;
                        key.style.borderTopLeftRadius = radius;
                        key.style.borderTopRightRadius = radius;
                        key.style.borderBottomLeftRadius = radius;
                        key.style.borderBottomRightRadius = radius;
                    });
                }
                Capture(key, (_, _) => PadButton(name, true), null, _ => PadButton(name, false));
            }
            SelectPad(_padId);
            for (int i = 0; i < 2; i++)
            {
                int axis = i * 2;
                var socket = Field<VisualElement>("stick" + i);
                Capture(socket, (p, _) => Stick(socket, p, axis, false),
                    p => Stick(socket, p, axis, false), p => Stick(socket, p, axis, true));
            }
            Capture(_screen, (p, _) => Sample(p, "began"), p => Sample(p, "moved"), p => Sample(p, "ended"));
            _screen.generateVisualContent += ctx => DrawTouch(ctx.painter2D);
            SetupTimeline();
            Show("marquee", false);
        }

        // 可见性切换保留控件状态。
        private void Show(string name, bool visible) =>
            Field<VisualElement>(name).style.display = visible ? DisplayStyle.Flex : DisplayStyle.None;

        // 布局变化时重建键帽的显示文字和输入映射。
        private void RebuildKeys()
        {
            var root = Field<VisualElement>("caps");
            root.Clear();
            _legends.Clear();
            foreach (var cap in _caps)
            {
                _keyTemplate.CloneTree(root);
                var label = (Label)root.ElementAt(root.childCount - 1);
                label.text = cap.Label;
                label.tooltip = cap.Keys + " · " + cap.Mode;
                label.userData = cap.Keys.Split('+');
                label.EnableInClassList("modifier", cap.W > 1 || cap.Y == 0);
                label.EnableInClassList("accent", cap.Keys is "W" or "A" or "S" or "D" or "Enter" or "RightCtrl");
                _legends.Add(cap, label);
            }
            ResizeViews();
        }

        // 设置绝对布局矩形。
        private static void Place(VisualElement view, Rect box)
        {
            view.style.left = box.x;
            view.style.top = box.y;
            view.style.width = box.width;
            view.style.height = box.height;
        }

        // 在可用空间内居中三个界面，手机按实际渲染画幅留边。
        private void ResizeViews()
        {
            var size = Field<VisualElement>("canvas").contentRect.size;
            if (!(size.x > 0 && size.y > 0))
                return;
            ResizeKeyboard();
            float scale = Mathf.Min((size.x - 30) / 640, (size.y - 18) / 390);
            var pad = new Vector2(640, 390) * scale;
            Place(Field<VisualElement>("controller"), new Rect((size - pad) / 2, pad));
            foreach (var key in _padKeys ?? Enumerable.Empty<Label>())
            {
                if (key.ClassListContains("trigger"))
                    key.style.paddingBottom = 8 * scale;
                if (key.ClassListContains("bumper"))
                    key.style.paddingBottom = 12 * scale;
                if (!key.ClassListContains("press"))
                    key.style.fontSize = Mathf.Max(9, scale * (key.ClassListContains("face") ? 27 : 16));
            }
            Field<Label>("emblem").style.fontSize = 22 * scale;
            size = Field<VisualElement>("phoneStage").contentRect.size;
            if (!(size.x > 0 && size.y > 0))
                return;
            float aspect = _aspect > 0 ? _aspect : 16f / 9;
            float width = Mathf.Min(size.x - 42, (size.y - 34) * aspect);
            var phone = new Vector2(width, width / aspect) + Vector2.one * 12;
            Place(Field<VisualElement>("phoneFrame"), new Rect((size - phone) / 2, phone));
        }

        // 将布局单位换算为独立的键帽边界。
        private void PositionKeys()
        {
            foreach (var pair in _legends)
            {
                var cap = pair.Key;
                var position = new Vector2(cap.X, cap.Y);
                if (_movingKeys && _selection.Contains(cap))
                    position += _dragDelta;
                var pos = _origin + position * _unit;
                var size = new Vector2(cap.W, cap.H) * _unit;
                float gap = Mathf.Clamp(_unit * .065f, 1, 5);
                Place(pair.Value, new Rect(pos + Vector2.one * gap, size - Vector2.one * (gap * 2)));
                float limit = (size.x - 2 * gap - 3) / Mathf.Max(1, (cap.Label?.Length ?? 0) * .62f);
                pair.Value.style.fontSize = Mathf.Clamp(Mathf.Min(_unit * .32f, limit), 8, 19);
            }
        }

        // 键盘根据当前布局真实边界适配画布，包括负坐标和新增行。
        private void ResizeKeyboard()
        {
            if (_board == null)
                return;
            Vector2 size = _board.contentRect.size;
            if (!(size.x > 32 && size.y > 24))
                return;
            float left = 0;
            float top = 0;
            float right = 1;
            float bottom = 1;
            if (_caps.Count > 0)
            {
                left = _caps.Min(cap => cap.X);
                top = _caps.Min(cap => cap.Y);
                right = _caps.Max(cap => cap.X + cap.W);
                bottom = _caps.Max(cap => cap.Y + cap.H);
            }
            var extent = new Vector2(right - left, bottom - top);
            _unit = Mathf.Min((size.x - 28) / extent.x, (size.y - 24) / extent.y) * _zoom;
            _origin = (size - extent * _unit) / 2 - new Vector2(left, top) * _unit + _pan;
            Field<Label>("zoom-level").text = $"{Mathf.RoundToInt(_zoom * 100)}%";
            PositionKeys();
        }

        // 缩放时保持光标或画布中心下的键盘位置。
        private void ZoomKeyboard(float zoom, Vector2 pivot)
        {
            if (_keyPointer >= 0)
                return;
            float next = Mathf.Clamp(zoom, .45f, 4);
            float ratio = next / _zoom;
            _pan = (pivot - _board.contentRect.center) * (1 - ratio) + _pan * ratio;
            _zoom = next;
            ResizeKeyboard();
        }

        // 为键盘单独处理捕获与取消，编辑手势和游戏输入共用命中坐标。
        private void SetupKeyboardGestures()
        {
            _board.RegisterCallback<GeometryChangedEvent>(_ => ResizeKeyboard());
            _board.RegisterCallback<WheelEvent>(e =>
            {
                ZoomKeyboard(_zoom * Mathf.Pow(1.09f, -e.delta.y), e.localMousePosition);
                e.StopPropagation();
            });
            _board.RegisterCallback<PointerDownEvent>(e =>
            {
                // 允许左键选择或输入、中键平移。外部控制期间保留独占权。
                if (_keyPointer >= 0 || ExternalInput || _driver.Playing || (e.button != 0 && e.button != 2))
                    return;
                _keyPointer = e.pointerId;
                _keyButton = e.button;
                _board.Focus();
                _board.CapturePointer(e.pointerId);
                bool extend = e.shiftKey || e.ctrlKey || e.commandKey;
                Guard(() => BeginKey(_board.WorldToLocal(e.position), e.button, extend));
                e.StopPropagation();
            });
            _board.RegisterCallback<PointerMoveEvent>(e =>
            {
                if (_keyPointer == e.pointerId)
                    Guard(() => MoveKey(_board.WorldToLocal(e.position)));
            });
            _board.RegisterCallback<PointerUpEvent>(e =>
            {
                if (_keyPointer != e.pointerId)
                    return;
                if (_keyButton != e.button)
                    return;
                Guard(() => EndKey(_board.WorldToLocal(e.position)));
                e.StopPropagation();
            });
            _board.RegisterCallback<PointerCaptureOutEvent>(e =>
            {
                if (_keyPointer == e.pointerId)
                    Guard(CancelKeyboardInput);
            });
            _board.RegisterCallback<PointerCancelEvent>(e =>
            {
                if (_keyPointer == e.pointerId)
                    Guard(CancelKeyboardInput);
            });
            _board.RegisterCallback<KeyDownEvent>(e =>
            {
                if (e.keyCode != KeyCode.Escape)
                    return;
                Guard(CancelKeyboardInput);
                e.StopPropagation();
            });
        }

        // 命中键帽后按模式输入或选中，Shift、Ctrl 和 Command 支持追加或移除。
        private void BeginKey(Vector2 point, int button, bool extend)
        {
            _panning = button == 2;
            _previous = point;
            if (_panning)
                return;
            Cap hit = null;
            foreach (var pair in _legends)
            {
                if (pair.Value.layout.Contains(point))
                    hit = pair.Key;
            }
            if (!_editing)
            {
                _drag = hit;
                if (hit == null)
                    return;
                if (hit.Mode != "Toggle" || !_held.Remove(hit))
                    _held[hit] = Now;
                Repeat();
                PaintKeys();
                return;
            }

            _anchor = point;
            if (hit == null)
            {
                _marquee = true;
                _boxBaseline.Clear();
                if (extend)
                    _boxBaseline.UnionWith(_selection);
                SelectCap(null, extend);
                return;
            }
            if (extend && _selection.Remove(hit))
            {
                SelectCap(_selection.FirstOrDefault(), true);
                return;
            }
            SelectCap(hit, extend || _selection.Contains(hit));
            _drag = hit;
        }

        // 在拖动期间只预览位置。框选即时更新多选和属性栏。
        private void MoveKey(Vector2 point)
        {
            if (_panning)
            {
                _pan += point - _previous;
                _previous = point;
                ResizeKeyboard();
                return;
            }
            if (_marquee)
            {
                var min = Vector2.Min(point, _anchor);
                var bounds = new Rect(min, Vector2.Max(point, _anchor) - min);
                Place(Field<VisualElement>("marquee"), bounds);
                Show("marquee", true);
                _selection.Clear();
                _selection.UnionWith(_boxBaseline);
                foreach (var pair in _legends)
                {
                    if (bounds.Overlaps(pair.Value.layout))
                        _selection.Add(pair.Key);
                }
                SelectCap(_selection.FirstOrDefault(), true);
                return;
            }
            if (!_editing || _drag == null || _unit <= 0)
                return;
            if (!_movingKeys && (point - _anchor).sqrMagnitude < 16)
                return;
            _movingKeys = true;
            var delta = (point - _anchor) / _unit;
            _dragDelta = new Vector2(Mathf.Round(delta.x * 4), Mathf.Round(delta.y * 4)) / 4;
            PositionKeys();
        }

        // 松手后才提交实际拖移，单击和零位移均不产生历史。
        private void EndKey(Vector2 point)
        {
            if (_editing)
                MoveKey(point);
            var delta = _dragDelta;
            CancelKeyboardInput();
            if (delta == Vector2.zero)
                return;
            EditLayout(next =>
            {
                foreach (var cap in next)
                {
                    if (!IsSelected(cap))
                        continue;
                    cap.X += delta.x;
                    cap.Y += delta.y;
                }
            });
        }

        // 按手势状态回收输入和预览，捕获意外丢失时不提交布局。
        private void CancelKeyboardInput()
        {
            var key = _editing ? null : _drag;
            CancelKeyboardGesture();
            if (key != null && key.Mode is "Hold" or "Repeat")
            {
                _held.Remove(key);
                Repeat();
                PaintKeys();
            }
        }

        // 清除当前指针捕获和键帽预览。
        private void CancelKeyboardGesture()
        {
            int pointer = _keyPointer;
            _keyPointer = -1;
            _drag = null;
            _marquee = false;
            _panning = false;
            _movingKeys = false;
            _dragDelta = Vector2.zero;
            _boxBaseline.Clear();
            if (_board == null)
                return;
            if (pointer >= 0 && _board.HasPointerCapture(pointer))
                _board.ReleasePointer(pointer);
            Show("marquee", false);
            PositionKeys();
        }

        // 显示布局选择、按键预览和游戏输入，组合键要求所有成员均按下。
        private void PaintKeys()
        {
            foreach (var pair in _legends)
            {
                var cap = pair.Key;
                pair.Value.EnableInClassList("selected", _editing && _selection.Contains(cap));
                bool down = !_editing && (_held.ContainsKey(cap) ||
                    (_driver.Keys.Length > 0 && ((string[])pair.Value.userData).All(key => _driver.Keys.Contains(key))));
                pair.Value.EnableInClassList("down", down);
            }
        }

        // 汇总所有持有者，按时间控制连发。
        private void Repeat()
        {
            if (_held.Count == 0 && _last.Length == 0)
                return;
            var keys = HashSetPool<string>.Get();
            var expired = ListPool<Cap>.Get();
            try
            {
                foreach (var pair in _held)
                {
                    var cap = pair.Key;
                    double elapsed = (Now - pair.Value) * 1000;
                    if (cap.Mode == "Tap" && elapsed >= cap.PressMs)
                    {
                        expired.Add(cap);
                        continue;
                    }
                    if (cap.Mode == "Repeat" && elapsed % (cap.PressMs + cap.GapMs) >= cap.PressMs)
                        continue;
                    foreach (var key in cap.Keys.Split('+'))
                        keys.Add(key);
                }
                foreach (var cap in expired)
                    _held.Remove(cap);
                string snapshot = string.Join("+", keys);
                if (snapshot == _last)
                    return;
                if (EditorApplication.isPlaying && !EditorApplication.isPaused)
                    _driver.Send(new Batch { Keys = keys.ToArray() });
                _last = snapshot;
            }
            finally
            {
                HashSetPool<string>.Release(keys);
                ListPool<Cap>.Release(expired);
            }
        }

        // 手动控制时立即绘制本地状态，回放或远程接管时显示设备状态。
        private bool RemotePad => _driver.Playing || ExternalInput;

        // 复用同一套手柄控件，按选中编号读取和修改设置。
        private void BindPads()
        {
            for (int i = 0, count = _localPads.Length; i < count; i++)
            {
                int id = i + 1;
                string name = "pad-" + id;
                _localPads[i].Selector = Field<Button>(name);
                Bind(name, () => SelectPad(id));
            }
            Bind("release-pad", ReleasePad);
            Field<Slider>("dead").RegisterValueChangedCallback(e => LocalPad.DeadZone = e.newValue);
            Field<Toggle>("lock").RegisterValueChangedCallback(e => Guard(() =>
            {
                LocalPad.Locked = e.newValue;
                if (!e.newValue)
                    ReleasePad();
            }));
        }

        // 切换只刷新控件，不向游戏补发输入或中断外部租约。
        private void SelectPad(int id)
        {
            _padId = id;
            Field<Toggle>("lock").SetValueWithoutNotify(LocalPad.Locked);
            Field<Slider>("dead").SetValueWithoutNotify(LocalPad.DeadZone);
            Field<Label>("emblem").text = "P" + id;
            DisplayPad();
        }

        // 仅让当前手柄回中，保留已注册设备及其他手柄的输入。
        private void ReleasePad()
        {
            if (RemotePad)
                return;
            bool held = LocalPad.Held;
            LocalPad.Clear();
            if (held)
            {
                SendPad();
            }
            else
            {
                DisplayPad();
            }
        }

        // 编辑模式和暂停时只预览，播放时同步实际设备。
        private void SendPad()
        {
            if (RemotePad)
                return;
            DisplayPad();
            if (!EditorApplication.isPlaying)
                return;
            if (EditorApplication.isPaused)
                return;
            var input = new PadInput
            {
                Id = _padId, Buttons = LocalPad.Buttons.ToArray(), Axes = (float[])LocalPad.Axes.Clone()
            };
            _driver.Send(new Batch { Gamepads = new[] { input } });
        }

        // 将按住、锁定和模拟轴反馈到同一批控件。
        private void DisplayPad()
        {
            bool remote = RemotePad;
            var local = LocalPad;
            var device = _driver.Pad(_padId);
            var state = device.State;
            float lt = remote ? state.leftTrigger : local.Axes[4];
            float rt = remote ? state.rightTrigger : local.Axes[5];
            Field<VisualElement>("pad-controls").SetEnabled(!remote);
            Field<Button>("release-pad").SetEnabled(!remote && local.Held);
            for (int i = 0, count = _localPads.Length; i < count; i++)
            {
                int id = i + 1;
                var panel = _localPads[i];
                var selector = panel.Selector;
                bool held = remote ? _driver.Pad(id).Input.Held : panel.Held;
                selector.EnableInClassList("on", id == _padId);
                if (selector.ClassListContains("held") != held)
                {
                    selector.EnableInClassList("held", held);
                    selector.text = held ? $"P{id} · 输入中" : $"P{id}";
                }
            }
            foreach (var key in _padKeys)
            {
                bool pressed = key.name switch
                {
                    "LT" => lt > 0,
                    "RT" => rt > 0,
                    _ => remote ? device.Pressed((GamepadButton)key.userData) : local.Buttons.Contains(key.name)
                };
                // 轻触只延长所属手柄的本地反馈，远程状态始终以实际投递为准。
                if (!remote && local.HighlightUntil.TryGetValue(key.name, out double until) && Now < until)
                    pressed = true;
                key.EnableInClassList("down", pressed);
            }
            for (int i = 0; i < 2; i++)
            {
                var stick = Field<VisualElement>("stick" + i);
                var thumb = stick.Q<VisualElement>("thumb");
                var position = i == 0 ? state.leftStick : state.rightStick;
                float x = remote ? position.x : local.Axes[i * 2];
                float y = remote ? position.y : local.Axes[i * 2 + 1];
                stick.EnableInClassList("engaged", x != 0 || y != 0);
                thumb.style.left = Length.Percent(14 + 32 * x);
                thumb.style.top = Length.Percent(14 - 32 * y);
                stick.tooltip = $"{x:F2}, {y:F2}";
            }
            Field<Slider>("lt").SetValueWithoutNotify(lt);
            Field<Slider>("rt").SetValueWithoutNotify(rt);
        }

        // 模拟连续扳机值。
        private void Trigger(int index, float value)
        {
            if (RemotePad)
                return;
            LocalPad.Axes[index] = value;
            SendPad();
        }

        // 扳机和面键共用按压与锁定逻辑。
        private void PadButton(string name, bool down)
        {
            if (RemotePad)
                return;
            var pad = LocalPad;
            bool locked = pad.Locked;
            if (down && !locked)
                pad.HighlightUntil[name] = Now + .10;
            if (!down && locked)
                return;
            if (name is "LT" or "RT")
            {
                int index = name == "LT" ? 4 : 5;
                // 锁定时再次点击已按下的扳机会释放，普通模式松手就释放。
                Trigger(index, down && (!locked || pad.Axes[index] == 0) ? 1 : 0);
                return;
            }
            // 普通模式按下即加入，锁定时按下已持有的按钮则只移除。
            if (down && (!locked || !pad.Buttons.Remove(name)))
                pad.Buttons.Add(name);
            if (!down && !pad.Buttons.Remove(name))
                return;
            SendPad();
        }

        // 按摇杆实际直径处理死区、回中和锁定。
        private void Stick(VisualElement socket, Vector2 point, int axis, bool up)
        {
            if (RemotePad)
                return;
            var center = socket.contentRect.center;
            if (center.x <= 0)
                return;
            var offset = Vector2.ClampMagnitude((point - center) / center.x, 1);
            var pad = LocalPad;
            // 死区内或未锁定时松手均回中，其他情况保留当前偏移。
            if (offset.magnitude < pad.DeadZone || (up && !pad.Locked))
                offset = Vector2.zero;
            pad.Axes[axis] = offset.x;
            pad.Axes[axis + 1] = -offset.y;
            if (up)
            {
                SendPad();
                return;
            }
            DisplayPad();
            if (EditorApplication.isPlaying && !EditorApplication.isPaused)
                _driver.SendStick(_padId, pad.Axes);
        }

        // 采集手指在纯黑屏幕内的位置。边框不参与坐标变换。
        private void Sample(Vector2 position, string phase)
        {
            if (_phone.Recording || _previewing)
                return;
            if (phase == "began")
            {
                _stroke = new List<Batch>();
                PlayModeWindow.GetRenderingResolution(out uint width, out uint height);
                if (_clip.SourceSize == null && width > 0 && height > 0)
                    _clip.SourceSize = new[] { (int)width, (int)height };
                _began = Now;
                _id = NextId();
            }
            if (_stroke == null)
                return;
            var point = Rect.PointToNormalized(_screen.contentRect, position);
            _stroke.Add(new Batch
            {
                TUs = Field<IntegerField>("offset").value * 1000L + (long)((Now - _began) * 1000000),
                Touches = new[] { new Contact { Id = _id, X = point.x, Y = point.y, Phase = phase } }
            });
            if (phase != "ended")
                return;
            var next = Files.Read<Clip>(Files.Json(_clip));
            next.Batches = next.Batches
                .Concat(_stroke)
                .OrderBy(b => b.TUs)
                .ToList();
            _stroke = null;
            SetClip(Files.Json(next));
            _selectedId = _id;
        }

        // 在 UI Toolkit 网格上绘制圆点。
        private static void Dot(Painter2D painter, Vector2 point, float radius, Color color)
        {
            painter.fillColor = color;
            painter.BeginPath();
            painter.Arc(point, radius, 0, 360);
            painter.Fill();
        }

        // 将轨迹和时间轴绘制到各自的元素，空片段不绘制任何内容。
        private void DrawTouch(Painter2D painter)
        {
            var size = _screen.contentRect.size;
            var last = DictionaryPool<int, Vector2>.Get();

            try
            {
                foreach (var batch in _clip.Batches)
                {
                    foreach (var touch in batch.Touches)
                    {
                        int id = touch.Id;
                        var point = Vector2.Scale(size, new Vector2(touch.X, touch.Y));
                        var color = TrackColor(id);
                        if (last.TryGetValue(id, out var from) && touch.Phase != "began")
                        {
                            painter.strokeColor = color;
                            painter.lineWidth = id == _selectedId ? 3 : 2;
                            painter.BeginPath();
                            painter.MoveTo(from);
                            painter.LineTo(point);
                            painter.Stroke();
                        }
                        last[id] = point;
                        if (touch.Phase != "moved" || (_clip.Batches.Count < 100 && _selectedId == id))
                            Dot(painter, point, touch.Phase == "moved" ? 3 : 5, color);
                    }
                }
                if (_stroke == null)
                    return;
                foreach (var batch in _stroke)
                {
                    var t = batch.Touches[0];
                    Dot(painter, Vector2.Scale(size, new Vector2(t.X, t.Y)), 3, TrackColor(t.Id));
                }
            }
            finally
            {
                DictionaryPool<int, Vector2>.Release(last);

            }
        }

        // 将虚拟设备状态映射回当前可见页。
        private void RefreshView(uint width, uint height)
        {
            if (_tab == 0)
            {
                PaintKeys();
                return;
            }
            if (_tab == 1)
            {
                DisplayPad();
                return;
            }
            var source = _clip.SourceSize;
            float aspect = source == null ? width / (float)Math.Max(1u, height) : source[0] / (float)source[1];
            if (!Mathf.Approximately(aspect, _aspect))
            {
                _aspect = aspect;
                ResizeViews();
            }
            UpdateTimeline(width, height);
        }

        // 分配未使用的手指标识。
        private int NextId() => _clip.Batches.SelectMany(b => b.Touches).Select(t => t.Id).DefaultIfEmpty().Max() + 1;

        // 单独变换一条轨道，保留同批次其他指和键盘状态。
        private void Track(string operation, long? delta = null)
        {
            int id = _selectedId;
            long shift = delta ?? Field<IntegerField>("shift").value * 1000L;
            if (!_rows.ContainsKey(id))
                throw new InvalidOperationException("请先录制或选择手指轨道");
            var next = Files.Read<Clip>(Files.Json(_clip));
            int target = operation == "clone" ? NextId() : id;
            foreach (var batch in next.Batches.ToArray())
            {
                var selected = batch.Touches.Where(t => t.Id == id).ToArray();
                if (selected.Length == 0)
                    continue;
                if (operation != "clone")
                    batch.Touches = batch.Touches.Where(t => t.Id != id).ToArray();
                if (operation != "delete")
                    next.Batches.Add(new Batch
                    {
                        TUs = batch.TUs + shift,
                        Touches = selected.Select(t =>
                            new Contact { Id = target, Phase = t.Phase, X = t.X, Y = t.Y }).ToArray()
                    });
            }
            next.Batches = next.Batches
                .Where(b => b.Touches.Length > 0 || b.Keys != null || b.HasPadInput)
                .OrderBy(b => b.TUs)
                .ToList();
            if (next.Batches.Count == 0)
                ReplaceClip(next);
            else
                SetClip(Files.Json(next));
            _selectedId = target;
        }
    }
}
