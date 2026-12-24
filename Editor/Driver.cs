using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using Phase = UnityEngine.InputSystem.TouchPhase;

namespace TControl
{
    internal sealed class VirtualPad
    {
        // 此槽位最近投递的完整快照，未发送的批次不影响回读。
        internal readonly PadInput Input;
        // 当前会话按需注册的独立设备。
        internal Gamepad Device { get; private set; }
        // 经过单位圆限制和扳机按键转换后的实际投递目标。
        internal GamepadState State { get; private set; }

        // 为每个编号准备独立的初始快照，不提前注册设备。
        internal VirtualPad(int id)
        {
            Input = new PadInput { Id = id, Buttons = Array.Empty<string>(), Axes = new float[6] };
        }

        // 场景可按设备名称识别手柄，不依赖 Gamepad.current 或设备加入顺序。
        internal void Prepare() => Device ??= InputSystem.AddDevice<Gamepad>($"TControlP{Input.Id}");

        // 合并本手柄的部分变化，并将完整设备状态放入本次输入更新。
        internal void Apply(PadInput change)
        {
            Input.Merge(change);
            var axes = Input.Axes;
            var state = new GamepadState
            {
                leftStick = Vector2.ClampMagnitude(new Vector2(axes[0], axes[1]), 1),
                rightStick = Vector2.ClampMagnitude(new Vector2(axes[2], axes[3]), 1),
                leftTrigger = axes[4],
                rightTrigger = axes[5]
            };
            foreach (string name in Input.Buttons)
            {
                var button = Clip.Parse<GamepadButton>(name);
                // 扳机的枚举值位于数字按键掩码之外，点按时按满量程发送。
                if (button == GamepadButton.LeftTrigger)
                {
                    state.leftTrigger = 1;
                }
                else if (button == GamepadButton.RightTrigger)
                {
                    state.rightTrigger = 1;
                }
                else
                {
                    state = state.WithButton(button);
                }
            }
            State = state;
            Device.MakeCurrent();
            InputSystem.QueueStateEvent(Device, state);
        }

        // 面板反馈与设备校验共用数字按键位，同一按键的不同枚举别名对应同一位。
        internal bool Pressed(GamepadButton button) => (State.buttons & (1u << (int)button)) != 0;

        // 按标准手柄的连续数字按键位逐位回读，包含释放和未变化的按键。
        internal bool Matches()
        {
            if (Device == null)
                return true;
            if (!Device.added)
                return false;
            for (int bit = (int)GamepadButton.DpadUp; bit <= (int)GamepadButton.Select; bit++)
            {
                var button = (GamepadButton)bit;
                if (Device[button].isPressed != Pressed(button))
                    return false;
            }
            const float tolerance = .01f;
            // 摇杆和扳机均比较未处理值，避免游戏的死区设置影响回执。
            return Vector2.Distance(Device.leftStick.ReadUnprocessedValue(), State.leftStick) <= tolerance
                && Vector2.Distance(Device.rightStick.ReadUnprocessedValue(), State.rightStick) <= tolerance
                && Mathf.Abs(Device.leftTrigger.ReadUnprocessedValue() - State.leftTrigger) <= tolerance
                && Mathf.Abs(Device.rightTrigger.ReadUnprocessedValue() - State.rightTrigger) <= tolerance;
        }

        // 循环回放保留设备身份，只将状态复位。
        internal void Reset()
        {
            if (Device?.added == true)
                InputSystem.ResetDevice(Device, true);
            State = default;
            Input.Buttons = Array.Empty<string>();
            Input.Axes = new float[6];
        }

        // 结束会话时仅移除本槽位创建的设备。
        internal void Remove()
        {
            if (Device?.added == true)
                InputSystem.RemoveDevice(Device);
            Device = null;
        }
    }

    internal sealed class Driver
    {
        // 已投递的活动指。
        internal readonly Dictionary<int, Contact> Fingers = new();
        // 按键快照。
        internal string[] Keys = Array.Empty<string>();
        // 兼容旧状态查询，顶层手柄字段只反映 P1。
        internal string[] Buttons => _pads[0].Input.Buttons;
        // P1 的摇杆与扳机。
        internal float[] Axes => _pads[0].Input.Axes;
        // 对外只报告本会话已创建的手柄，按编号排序。
        internal IEnumerable<PadInput> Gamepads => _pads
            .Where(pad => pad.Device != null)
            .Select(pad => pad.Input);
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
        private PadInput _stickMotion;
        // 包含排队事件的活动指。
        private readonly HashSet<int> _planned = new();
        // 本会话键盘。
        private Keyboard _keyboard;
        // 窗口、实时输入和回放共享同一组按编号隔离的手柄。
        private readonly VirtualPad[] _pads = Enumerable
            .Range(1, PadInput.MaxCount)
            .Select(id => new VirtualPad(id))
            .ToArray();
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

        // 获取指定手柄最近投递的状态，供窗口切换预览。
        internal VirtualPad Pad(int id) => _pads[id - 1];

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
            if (batch.Keys != null)
                return false;
            if (batch.HasPadInput)
                return false;
            foreach (var touch in batch.Touches)
                if (touch.Phase != "moved")
                    return false;
            return true;
        }

        // 整批校验成功后才接受实时输入。
        internal void Send(Batch batch)
        {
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
            try
            {
                Prepare(batch);
            }
            catch
            {
                Stop();
                throw;
            }
            _stickMotion = null;
            foreach (var touch in batch.Touches)
                Clip.Transition(_planned, touch.Id, touch.Phase);
            _pending.Enqueue(batch);
        }

        // 仅面板摇杆使用覆盖式采样，其余来源维持原始批次语义。
        internal void SendStick(int id, float[] axes)
        {
            if (_stickMotion?.Id == id)
            {
                Array.Copy(axes, _stickMotion.Axes, axes.Length);
                return;
            }
            var motion = new PadInput { Id = id, Axes = (float[])axes.Clone() };
            Send(new Batch { Gamepads = new[] { motion } });
            _stickMotion = motion;
        }

        // 在更新循环外完成设备注册，防止设备布局变化影响当前状态缓冲。
        private void Prepare(Batch batch)
        {
            if (batch.Keys != null)
                _keyboard ??= InputSystem.AddDevice<Keyboard>();
            if (batch.HasPadInput)
            {
                foreach (var input in batch.PadInputs())
                    _pads[input.Id - 1].Prepare();
            }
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
            if (batch.Keys != null)
            {
                Keys = batch.Keys;
                _keyboard.MakeCurrent();
                InputSystem.QueueStateEvent(_keyboard, new KeyboardState(Keys.Select(Clip.Parse<Key>).ToArray()));
            }
            if (batch.HasPadInput)
            {
                foreach (var input in batch.PadInputs())
                {
                    if (input == _stickMotion)
                        _stickMotion = null;
                    _pads[input.Id - 1].Apply(input);
                }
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
            // 全部已注册手柄、键盘和触点都符合预期时，本次更新才算匹配。
            bool matched = Keys.All(k => _keyboard[Clip.Parse<Key>(k)].isPressed)
                && Array.TrueForAll(_pads, pad => pad.Matches())
                && contacts.Length == Fingers.Count && contacts.All(Fingers.ContainsKey);
            if (_taskPlayback)
                matched = matched && KeyReleasesMatch();
            _previousKeys = Keys;
            ReadUpdates++;
            ReadIndex = AppliedCount;
            if (!matched)
                FirstMismatch ??= ReadIndex;
            Receipts.Enqueue(new { Index, Frame, tUs = _time, contacts, matched,
                elapsedUs = (long)((EditorApplication.timeSinceStartup - _start) * 1000000) });
            if (Receipts.Count > 128)
                Receipts.Dequeue();
        }

        // 检查任务中上次按下而本次已释放的键。
        private bool KeyReleasesMatch()
        {
            foreach (string name in _previousKeys)
            {
                var key = Clip.Parse<Key>(name);
                if (_keyboard[key].isPressed && !Keys.Any(current => Clip.Parse<Key>(current) == key))
                    return false;
            }

            return true;
        }

        // 重置自建设备以触发按键和触摸取消。
        private void ResetDevices()
        {
            if (_keyboard?.added == true)
                InputSystem.ResetDevice(_keyboard, true);
            foreach (var pad in _pads)
                pad.Reset();
            if (_screen?.added == true)
                InputSystem.ResetDevice(_screen, true);
            Keys = Array.Empty<string>();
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
                foreach (var pad in _pads)
                    pad.Remove();
                if (_screen?.added == true)
                    InputSystem.RemoveDevice(_screen);
            }
            finally
            {
                _keyboard = null;
                _screen = null;
                InputSystem.settings.editorInputBehaviorInPlayMode = _routing;
                InputSystem.settings.backgroundBehavior = _background;
                Application.runInBackground = _runInBackground;
            }
        }
    }
}
