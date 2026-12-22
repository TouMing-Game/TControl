using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using UnityEngine.Pool;

namespace TControl
{
    internal sealed class TouchReader
    {
        private sealed class Slot
        {
            // 当前接触序号。
            internal int Id;
            // 原始归一化横轴。
            internal float X;
            // 原始归一化纵轴。
            internal float Y;
            // 等待提交的阶段。
            internal string Phase;
        }

        // 各槽上次状态。
        private readonly Dictionary<int, Slot> _slots = new();
        // 输入流当前槽。
        private Slot _current;
        // 递增指号。
        private int _next;
        // 首次同步微秒。
        private long _origin = -1;
        // 横纵轴各自的最小和最大值。
        internal int[] Range;
        // 从自然方向到屏幕方向的四分之一圈数。
        internal int Rotation;
        // 显示内容在手机中的矩形。
        internal Rect Area = new Rect(0, 0, 1, 1);
        // 解析 getevent -t 的十六进制事件。
        private static readonly Regex Line = new(
            @"\[\s*(\d+)\.(\d+)\]\s+([0-9a-f]+)\s+([0-9a-f]+)\s+([0-9a-f]+)", RegexOptions.IgnoreCase);

        // 选择活动槽并保留未变化轴。
        private void Select(int index)
        {
            if (!_slots.TryGetValue(index, out _current))
            {
                _current = new Slot();
                _slots.Add(index, _current);
            }
        }

        // 每次同步最多输出一组变化。
        internal Batch Feed(string line)
        {
            var match = Line.Match(line);
            if (!match.Success)
                return null;
            var groups = match.Groups;
            int type = Convert.ToInt32(groups[3].Value, 16);
            int code = Convert.ToInt32(groups[4].Value, 16);
            int value = Convert.ToInt32(groups[5].Value, 16);
            if (type == 0 && code == 3)
                throw new IOException("触摸事件丢失，请重新录制");
            if (type == 0 && code == 0)
            {
                long us = long.Parse(groups[1].Value) * 1000000 +
                    long.Parse(groups[2].Value.PadRight(6, '0').Substring(0, 6));
                return Flush(us);
            }
            if (type != 3)
                return null;
            if (_current == null)
                Select(0);
            switch (code)
            {
                case 0x2f:
                    Select(value);
                    break;
                case 0x39:
                    if (value < 0)
                    {
                        if (_current.Id > 0)
                            _current.Phase = "ended";
                    }
                    else
                    {
                        if (_current.Id > 0)
                            throw new IOException("槽位未释放");
                        _current.Id = ++_next;
                        _current.Phase = "began";
                    }
                    break;
                case 0x35:
                case 0x36:
                    int i = code == 0x35 ? 0 : 2;
                    int min = Range[i];
                    float axis = (value - min) / (float)(Range[i + 1] - min);
                    if (i == 0)
                        _current.X = axis;
                    else
                        _current.Y = axis;
                    if (_current.Id > 0)
                        _current.Phase ??= "moved";
                    break;
            }
            return null;
        }

        // 将同一硬件报告的触点同时旋转、裁切和提交。
        private Batch Flush(long us)
        {
            var changed = ListPool<Contact>.Get();
            try
            {
                foreach (var slot in _slots.Values)
                {
                    if (slot.Phase == null)
                        continue;
                    float x = slot.X;
                    float y = slot.Y;
                    for (int i = 0; i < Rotation; i++)
                    {
                        float old = x;
                        x = y;
                        y = 1 - old;
                    }
                    x = (x - Area.x) / Area.width;
                    y = (y - Area.y) / Area.height;
                    if (slot.Phase == "began" && !(x >= 0 && x <= 1 && y >= 0 && y <= 1))
                        throw new IOException("触点位于内容区外，请校准");
                    changed.Add(new Contact
                    {
                        Id = slot.Id, Phase = slot.Phase, X = Mathf.Clamp01(x), Y = Mathf.Clamp01(y)
                    });
                    if (slot.Phase == "ended")
                        slot.Id = 0;
                    slot.Phase = null;
                }
                if (changed.Count == 0)
                    return null;
                if (_origin < 0)
                    _origin = us;
                return new Batch { TUs = us - _origin, Touches = changed.ToArray() };
            }
            finally
            {
                ListPool<Contact>.Release(changed);
            }
        }
    }

    internal sealed class Android
    {
        // 选中的设备。
        internal string Serial;
        // 触屏事件节点。
        internal string Node;
        // 触屏轴范围。
        internal int[] Range;
        // 槽位数。
        internal int Capacity;
        // 自然宽度。
        internal int Width;
        // 自然高度。
        internal int Height;
        // 当前方向。
        internal int Rotation;
        internal int W => Rotation % 2 == 0 ? Width : Height;
        internal int H => Rotation % 2 == 0 ? Height : Width;
        internal bool Recording => _process != null;
        // 边录边试开关。
        internal bool Live;
        // 仅持有自己的 adb 子进程。
        private Process _process;
        // 异步输出。
        private ConcurrentQueue<string> _lines;
        // 当前录制解析器。
        private TouchReader _reader;
        // 匹配前画幅。
        private uint _oldWidth;
        // 匹配前高度。
        private uint _oldHeight;
        // 下次检测旋转时间。
        private double _nextCheck;
        // 中断时需要取消的触点。
        private readonly Dictionary<int, Contact> _active = new();

        // 参数由固定命令和验证过的设备标识构成。
        private static Process Open(string args)
        {
            var exe = EditorPrefs.GetString("TControl.Adb", "adb");
            if (string.IsNullOrWhiteSpace(exe))
                exe = "adb";
            return Process.Start(new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            });
        }

        // 限时查询设备信息。
        private static string Query(string args)
        {
            using var process = Open(args);
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(3000))
            {
                process.Kill();
                throw new TimeoutException("ADB 超时");
            }
            if (process.ExitCode != 0)
                throw new IOException(errors.Result);
            return output.Result;
        }

        // 列出设备和授权状态。
        internal static string Devices() => Query("devices -l");

        // 探测方向。
        private int Direction()
        {
            var info = Query($"-s {Serial} shell dumpsys input");
            var match = Regex.Match(info, @"SurfaceOrientation:\s*(\d)|orientation=([0-3])");
            if (!match.Success)
                throw new IOException("无法识别方向，请检查 dumpsys input");
            return int.Parse(match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value);
        }

        // 仅接受目标设备上的协议 B 触屏。
        internal void Probe(string serial)
        {
            if (Recording || !Regex.IsMatch(serial, @"^[\w.:\-]+$"))
                throw new ArgumentException("请先停止录制并指定设备序列号");
            Node = null;
            Serial = serial;
            string prefix = $"-s {Serial} shell ";
            var sizes = Regex.Matches(Query(prefix + "wm size"), @"(\d+)x(\d+)");
            var size = sizes[sizes.Count - 1].Groups;
            Width = int.Parse(size[1].Value);
            Height = int.Parse(size[2].Value);
            Rotation = Direction();
            foreach (var part in Regex.Split(Query(prefix + "getevent -lp"), "add device"))
            {
                if (!part.Contains("ABS_MT_SLOT") || !part.Contains("ABS_MT_TRACKING_ID"))
                    continue;
                var node = Regex.Match(part, @"/dev/input/event\d+");
                var x = Regex.Match(part, @"ABS_MT_POSITION_X.*min (-?\d+), max (\d+)");
                var y = Regex.Match(part, @"ABS_MT_POSITION_Y.*min (-?\d+), max (\d+)");
                var slots = Regex.Match(part, @"ABS_MT_SLOT.*max (\d+)");
                if (!node.Success || !x.Success || !y.Success || !slots.Success)
                    continue;
                Range = new[] { int.Parse(x.Groups[1].Value), int.Parse(x.Groups[2].Value),
                    int.Parse(y.Groups[1].Value), int.Parse(y.Groups[2].Value) };
                Capacity = int.Parse(slots.Groups[1].Value) + 1;
                Node = node.Value;
                return;
            }
            throw new IOException("无可读协议 B 触屏，请检查授权或使用分轨录制");
        }

        // 保存原像素尺寸并更新固定预设。
        internal void MatchView(bool restore)
        {
            if (Recording)
                throw new InvalidOperationException("请先停止录制");
            if (restore)
            {
                if (_oldWidth == 0)
                    throw new InvalidOperationException("没有已保存尺寸");
                PlayModeWindow.SetCustomRenderingResolution(_oldWidth, _oldHeight, "TControl");
                _oldWidth = 0;
                return;
            }
            if (Node == null || PlayModeWindow.GetViewType() != PlayModeWindow.PlayModeViewTypes.GameView)
                throw new InvalidOperationException("请先探测设备并选择 Game View");
            if (_oldWidth == 0)
                PlayModeWindow.GetRenderingResolution(out _oldWidth, out _oldHeight);
            PlayModeWindow.SetCustomRenderingResolution((uint)W, (uint)H, "TControl");
        }

        // 独立队列隔离上一次录制的迟到输出。
        internal void Begin(Clip clip, bool live, int rotation, Rect area)
        {
            if (Node == null || Recording || rotation < 0 || rotation > 3 || area.width <= 0 || area.height <= 0)
                throw new InvalidOperationException("请先探测设备并核对参数");
            Rotation = rotation;
            PlayModeWindow.GetRenderingResolution(out uint width, out uint height);
            // 面板事件中的 Screen 尺寸可能属于工具窗口，以当前游戏渲染尺寸检查真机匹配。
            if (live && (!EditorApplication.isPlaying || width != W || height != H))
                throw new InvalidOperationException("边录边试需要播放模式和匹配的 Game View");
            _reader = new TouchReader { Range = Range, Rotation = rotation, Area = area };
            var queue = new ConcurrentQueue<string>();
            _lines = queue;
            _process = Open($"-s {Serial} shell getevent -t {Node}");
            _process.OutputDataReceived += (_, e) =>
            {
                if (e.Data != null)
                    queue.Enqueue(e.Data);
            };
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
            Live = live;
            _nextCheck = EditorApplication.timeSinceStartup + 2;
            clip.SourceSize = new[] { W, H };
            clip.Batches.Clear();
        }

        // 由编辑器主线程消费输入，断线和旋转时交给上层急停。
        internal void Tick(Clip clip, Driver driver)
        {
            if (!Recording)
                return;
            while (_lines.TryDequeue(out var line))
            {
                var batch = _reader.Feed(line);
                if (batch == null)
                    continue;
                clip.Batches.Add(batch);
                foreach (var touch in batch.Touches)
                {
                    if (touch.Phase == "ended")
                        _active.Remove(touch.Id);
                    else
                        _active[touch.Id] = touch;
                }
                if (Live)
                    driver.Send(batch);
            }
            if (_process.HasExited)
                throw new IOException("ADB 录制中断，请检查权限和连接");
            if (EditorApplication.timeSinceStartup < _nextCheck)
                return;
            _nextCheck += 2;
            if (Direction() != Rotation)
                throw new IOException("方向改变，请重新探测");
        }

        // 手动停止与异常中断均补齐取消事件。
        internal void End(Clip clip)
        {
            if (!Recording)
                return;
            using var process = _process;
            _process = null;
            if (_active.Count > 0)
            {
                clip.Batches.Add(new Batch
                {
                    TUs = clip.Batches.Last().TUs + 1,
                    Touches = _active.Values.Select(t =>
                        new Contact { Id = t.Id, Phase = "canceled", X = t.X, Y = t.Y }).ToArray()
                });
                _active.Clear();
            }
            if (!process.HasExited)
                process.Kill();
        }
    }
}
