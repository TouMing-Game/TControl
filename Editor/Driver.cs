using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.Pool;
using Phase = UnityEngine.InputSystem.TouchPhase;

namespace TControl
{
    internal sealed class Driver
    {
        // 已投递的活动指。
        internal readonly Dictionary<int, Contact> Fingers = new();
        // 按键快照。
        internal string[] Keys = Array.Empty<string>();
        // 手柄快照。
        internal string[] Buttons = Array.Empty<string>();
        // 摇杆与扳机。
        internal float[] Axes = new float[6];
        // 最近一次输入更新的帧号。
        internal int Frame;
        // 下一批索引。
        internal int Index;
        // 执行结果。
        internal string Result = "Idle";
        // 本次执行标识。
        internal string Run;
        // 最近的投递回执。
        internal readonly Queue<object> Receipts = new();
        // 首批实际放行前调用，返回 false 时等待下次游戏输入更新。
        private Func<bool> _firstBatch;
        // 任务回放要求每次数字输入变更具有独立的输入更新。
        private bool _taskPlayback;
        // 本轮回读前的键盘状态，用于检查已抬起的键。
        private string[] _previousKeys = Array.Empty<string>();
        // 本轮回读前的手柄状态，用于检查已抬起的按钮。
        private string[] _previousButtons = Array.Empty<string>();
        // 第一次投递的游戏帧。
        internal int FirstFrame { get; private set; }
        // 本轮已经回读的输入更新次数。
        internal int ReadUpdates { get; private set; }
        // 最新回读覆盖的累计投递批次数。
        internal int ReadIndex { get; private set; }
        // 首次不匹配的输入更新结束时的批次计数。
        internal int? FirstMismatch { get; private set; }
        // 当前 Run 已投递的总批数，包括循环的历史批次。
        internal int AppliedCount { get; private set; }
        // 实时批次。
        private readonly Queue<Batch> _pending = new();
        // 合并同一输入更新前的连续摇杆位移，按钮和扳机边沿保持独立。
        private Batch _stickMotion;
        // 包含排队事件的活动指。
        private readonly HashSet<int> _planned = new();
        // 本会话键盘。
        private Keyboard _keyboard;
        // 本会话手柄。
        private Gamepad _pad;
        // 本会话触屏。
        private Touchscreen _screen;
        // 原输入路由。
        private InputSettings.EditorInputBehaviorInPlayMode _routing;
        // 原焦点设置。
        private InputSettings.BackgroundBehavior _background;
        // 控制前的后台运行选项。
        private bool _runInBackground;
        // 回放起点秒数。
        private double _start;
        // 回放倍速。
        private float _speed;
        // 正在播放的片段。
        private Clip _clip;
        // 是否循环。
        private bool _loop;
        // 是否有待回读输入。
        private bool _sent;
        // 起始渲染宽度。
        private int _width;
        // 起始渲染高度。
        private int _height;
        // 当前批次微秒。
        private long _time;
        internal bool Playing => _clip != null;
        internal bool Active { get; private set; }

        // 建立临时输入路由，不修改已有设备和 Action 过滤器。
        private void Start()
        {
            if (!EditorApplication.isPlaying || EditorApplication.isPaused)
                throw new InvalidOperationException("请先进入播放模式并解除暂停");
            if (Active)
                return;
            _routing = InputSystem.settings.editorInputBehaviorInPlayMode;
            _background = InputSystem.settings.backgroundBehavior;
            _runInBackground = Application.runInBackground;
            Application.runInBackground = true;
            Active = true;
            _start = EditorApplication.timeSinceStartup;
            _width = 0;
            _height = 0;
            InputSystem.settings.backgroundBehavior = InputSettings.BackgroundBehavior.IgnoreFocus;
            InputSystem.settings.editorInputBehaviorInPlayMode =
                InputSettings.EditorInputBehaviorInPlayMode.AllDeviceInputAlwaysGoesToGameView;
            InputSystem.onBeforeUpdate += Before;
            InputSystem.onAfterUpdate += After;
            InputSystem.onEvent += Filter;
            Run = Guid.NewGuid().ToString("N");
            Receipts.Clear();
            Index = 0;
            FirstFrame = -1;
            ReadUpdates = 0;
            ReadIndex = 0;
            AppliedCount = 0;
            FirstMismatch = null;
            _previousKeys = Array.Empty<string>();
            _previousButtons = Array.Empty<string>();
            Result = "Running";
        }

        // 插件获得焦点时拦截实体鼠标的状态事件，避免点击面板同时操作游戏。
        private static void Filter(InputEventPtr input, InputDevice device)
        {
            if (device is not Mouse || EditorWindow.focusedWindow is not TControlWindow)
                return;
            if (input.IsA<StateEvent>() || input.IsA<DeltaStateEvent>())
                input.handled = true;
        }

        // 高频轨迹允许在同一游戏更新内追赶，按键边沿和触点生命周期必须分开处理。
        private static bool Motion(Batch batch)
        {
            if (batch.Keys != null || batch.Buttons != null || batch.Axes != null)
                return false;
            foreach (var touch in batch.Touches)
                if (touch.Phase != "moved")
                    return false;
            return true;
        }

        // 整批校验成功后才接受实时输入。
        internal void Send(Batch batch)
        {
            _stickMotion = null;
            if (Playing || _pending.Count >= 512)
                throw new InvalidOperationException("正在播放或实时队列已满");
            var probe = new Clip();
            if (_planned.Count > 0)
                probe.Batches.Add(new Batch
                {
                    Touches = _planned.Select(id => new Contact { Id = id, Phase = "began" }).ToArray()
                });
            probe.Batches.Add(batch);
            probe.Check(_screen?.touches.Count ?? 10, false);
            Start();
            Prepare(batch);
            foreach (var touch in batch.Touches)
                Clip.Transition(_planned, touch.Id, touch.Phase);
            _pending.Enqueue(batch);
        }

        // 仅面板摇杆使用覆盖式采样，其余来源维持原始批次语义。
        internal void SendStick(float[] axes)
        {
            if (_stickMotion != null)
            {
                Array.Copy(axes, _stickMotion.Axes, axes.Length);
                return;
            }
            var motion = new Batch { Axes = (float[])axes.Clone() };
            Send(motion);
            _stickMotion = motion;
        }

        // 在更新循环外完成设备注册，防止设备布局变化影响当前状态缓冲。
        private void Prepare(Batch batch)
        {
            if (batch.Keys != null)
                _keyboard ??= InputSystem.AddDevice<Keyboard>();
            if (batch.Buttons != null || batch.Axes != null)
                _pad ??= InputSystem.AddDevice<Gamepad>();
            if (batch.Touches.Length > 0)
                _screen ??= InputSystem.AddDevice<Touchscreen>();
        }

        // 使用独立副本，防止编辑时间线时改变执行内容。
        internal void Play(Clip clip, float speed, bool loop, Func<bool> firstBatch = null)
        {
            clip.Check();
            if (!(speed >= .1f && speed <= 8))
                throw new ArgumentException("倍速范围 0.1～8");
            Stop();
            Start();
            try
            {
                _firstBatch = firstBatch;
                _taskPlayback = firstBatch != null;
                _clip = Files.Read<Clip>(Files.Json(clip));
                foreach (var batch in _clip.Batches)
                    Prepare(batch);
                _start = EditorApplication.timeSinceStartup;
                _speed = speed;
                _loop = loop;
            }
            catch
            {
                Stop();
                throw;
            }
        }

        // 只在游戏输入更新前发送，保留相邻按下与抬起之间的一次采样。
        private void Before()
        {
            var type = InputState.currentUpdateType;
            if (type != InputUpdateType.Dynamic && type != InputUpdateType.Fixed && type != InputUpdateType.Manual)
                return;
            try
            {
                // 窗口事件中 Screen 可能返回工具窗口尺寸，只在游戏更新内锁定触屏坐标系。
                if (_screen != null && _width == 0)
                {
                    _width = Screen.width;
                    _height = Screen.height;
                }
                // 仅触摸依赖画幅，键盘与手柄允许游戏窗口自由缩放。
                if (_screen != null && (Screen.width != _width || Screen.height != _height))
                    throw new InvalidOperationException("画幅已改变");
                if (!Playing)
                {
                    if (_pending.Count > 0)
                    {
                        Apply(_pending.Dequeue());
                        while (_pending.Count > 0 && Motion(_pending.Peek()))
                            Apply(_pending.Dequeue());
                    }
                    return;
                }
                if (Index == _clip.Batches.Count)
                {
                    if (!_loop)
                    {
                        Stop("Completed");
                        return;
                    }
                    ResetDevices();
                    Index = 0;
                    _start = EditorApplication.timeSinceStartup;
                    return;
                }
                double due = (EditorApplication.timeSinceStartup - _start) * 1000000 * _speed;
                var first = _clip.Batches[Index];
                if (first.TUs > due)
                    return;
                if (_firstBatch != null)
                {
                    if (!_firstBatch())
                        return;
                    _firstBatch = null;
                    _start = EditorApplication.timeSinceStartup - first.TUs / (1000000d * _speed);
                    due = first.TUs;
                }
                do
                {
                    Apply(_clip.Batches[Index]);
                }
                // 任务需要独立回读数字输入边沿，高频移动仍可合并到同一次更新。
                while (Index < _clip.Batches.Count && _clip.Batches[Index].TUs <= due &&
                    ((!_taskPlayback && _clip.Batches[Index].TUs == first.TUs) || Motion(_clip.Batches[Index])));
            }
            catch (Exception error)
            {
                Stop(error.Message);
            }
        }

        // 将一批变化放入同一次游戏输入更新。
        private void Apply(Batch batch)
        {
            if (_stickMotion == batch)
                _stickMotion = null;
            if (batch.Keys != null)
            {
                Keys = batch.Keys;
                _keyboard.MakeCurrent();
                InputSystem.QueueStateEvent(_keyboard, new KeyboardState(Keys.Select(Clip.Parse<Key>).ToArray()));
            }
            if (batch.Axes != null || batch.Buttons != null)
            {
                Buttons = batch.Buttons ?? Buttons;
                Axes = batch.Axes ?? Axes;
                var state = new GamepadState
                {
                    leftStick = Vector2.ClampMagnitude(new Vector2(Axes[0], Axes[1]), 1),
                    rightStick = Vector2.ClampMagnitude(new Vector2(Axes[2], Axes[3]), 1),
                    leftTrigger = Axes[4], rightTrigger = Axes[5]
                };
                foreach (string button in Buttons)
                    state = state.WithButton(Clip.Parse<GamepadButton>(button));
                _pad.MakeCurrent();
                InputSystem.QueueStateEvent(_pad, state);
            }
            foreach (var touch in batch.Touches)
            {
                var phase = (Phase)Enum.Parse(typeof(Phase), touch.Phase, true);
                InputSystem.QueueStateEvent(_screen, new TouchState
                {
                    touchId = touch.Id, phase = phase,
                    position = new Vector2(touch.X * (_width - 1), (1 - touch.Y) * (_height - 1))
                });
                if (phase == Phase.Ended || phase == Phase.Canceled)
                    Fingers.Remove(touch.Id);
                else
                    Fingers[touch.Id] = touch;
            }
            _time = batch.TUs;
            if (AppliedCount == 0)
                FirstFrame = Time.frameCount;
            AppliedCount++;
            Index++;
            _sent = true;
        }

        // 回读虚拟设备，游戏业务是否响应由场景断言判定。
        private void After()
        {
            if (!_sent)
                return;
            _sent = false;
            Frame = Time.frameCount;
            var contacts = _screen?.touches.Where(t => t.press.isPressed)
                .Select(t => t.touchId.ReadValue()).ToArray() ?? Array.Empty<int>();
            bool matched = Keys.All(k => _keyboard[Clip.Parse<Key>(k)].isPressed)
                && Buttons.All(k => _pad[Clip.Parse<GamepadButton>(k)].isPressed)
                && contacts.Length == Fingers.Count && contacts.All(Fingers.ContainsKey);
            if (_taskPlayback)
                matched = matched && ReleasesAndAxesMatch();
            _previousKeys = Keys;
            _previousButtons = Buttons;
            ReadUpdates++;
            ReadIndex = AppliedCount;
            if (!matched)
                FirstMismatch ??= ReadIndex;
            Receipts.Enqueue(new { Index, Frame, tUs = _time, contacts, matched,
                elapsedUs = (long)((EditorApplication.timeSinceStartup - _start) * 1000000) });
            if (Receipts.Count > 128)
                Receipts.Dequeue();
        }

        // 回读任务实际释放的键和按钮，并验证已裁剪的手柄轴目标。
        private bool ReleasesAndAxesMatch()
        {
            foreach (string name in _previousKeys)
            {
                var key = Clip.Parse<Key>(name);
                if (_keyboard[key].isPressed && !Keys.Any(current => Clip.Parse<Key>(current) == key))
                    return false;
            }

            if (_pad == null)
                return true;
            foreach (string name in _previousButtons)
            {
                var button = Clip.Parse<GamepadButton>(name);
                if (_pad[button].isPressed && !Buttons.Any(current => Clip.Parse<GamepadButton>(current) == button))
                    return false;
            }

            const float tolerance = 0.01f;
            var left = Vector2.ClampMagnitude(new Vector2(Axes[0], Axes[1]), 1);
            var right = Vector2.ClampMagnitude(new Vector2(Axes[2], Axes[3]), 1);
            // 所有回读值均与虚拟设备实际写入的未处理值比较。
            return Vector2.Distance(_pad.leftStick.ReadUnprocessedValue(), left) <= tolerance
                && Vector2.Distance(_pad.rightStick.ReadUnprocessedValue(), right) <= tolerance
                && Mathf.Abs(_pad.leftTrigger.ReadUnprocessedValue() - Axes[4]) <= tolerance
                && Mathf.Abs(_pad.rightTrigger.ReadUnprocessedValue() - Axes[5]) <= tolerance;
        }

        // 重置自建设备以触发按键和触摸取消。
        private void ResetDevices()
        {
            if (_keyboard?.added == true)
                InputSystem.ResetDevice(_keyboard, true);
            if (_pad?.added == true)
                InputSystem.ResetDevice(_pad, true);
            if (_screen?.added == true)
                InputSystem.ResetDevice(_screen, true);
            Keys = Buttons = Array.Empty<string>();
            Axes = new float[6];
            Fingers.Clear();
            _planned.Clear();
            _pending.Clear();
            _stickMotion = null;
        }

        // 释放全部虚拟设备并还原路由。
        internal void Stop(string reason = "Stopped")
        {
            if (!Active)
                return;
            Active = false;
            Result = reason;
            _clip = null;
            _firstBatch = null;
            _taskPlayback = false;
            _sent = false;
            InputSystem.onBeforeUpdate -= Before;
            InputSystem.onAfterUpdate -= After;
            InputSystem.onEvent -= Filter;
            try
            {
                ResetDevices();
                if (_keyboard?.added == true)
                    InputSystem.RemoveDevice(_keyboard);
                if (_pad?.added == true)
                    InputSystem.RemoveDevice(_pad);
                if (_screen?.added == true)
                    InputSystem.RemoveDevice(_screen);
            }
            finally
            {
                _keyboard = null;
                _pad = null;
                _screen = null;
                InputSystem.settings.editorInputBehaviorInPlayMode = _routing;
                InputSystem.settings.backgroundBehavior = _background;
                Application.runInBackground = _runInBackground;
            }
        }
    }
}
