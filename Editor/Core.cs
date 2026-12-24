using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.Pool;

[assembly: InternalsVisibleTo("TControl.Tests.Editor")]
[assembly: InternalsVisibleTo("TQA.Editor")]
[assembly: InternalsVisibleTo("TQA.Tests.Editor")]

namespace TControl
{
    internal sealed class Cap
    {
        // 布局内稳定标识。
        public string Id = Guid.NewGuid().ToString("N");
        // 键帽文字。
        public string Label;
        // 用加号分隔的键位。
        public string Keys;
        // 按住、点按、锁定或连发。
        public string Mode = "Hold";
        // 网格横坐标。
        public float X;
        // 网格纵坐标。
        public float Y;
        // 网格宽度。
        public float W = 1;
        // 网格高度。
        public float H = 1;
        // 每次按住的毫秒数。
        public int PressMs = 65;
        // 连发间隔毫秒数。
        public int GapMs = 65;
    }

    internal sealed class Contact
    {
        [JsonProperty(Required = Required.Always)]
        // 片段内的手指标识。
        public int Id;
        // 接触阶段。
        public string Phase;
        [JsonProperty(Required = Required.Always)]
        // 从左向右的归一化坐标。
        public float X;
        [JsonProperty(Required = Required.Always)]
        // 从上向下的归一化坐标。
        public float Y;
    }

    internal sealed class PadInput
    {
        // 对应窗口的 P1～P4，与物理设备顺序无关。
        internal const int MaxCount = 4;
        // 手柄编号从 1 开始。
        [JsonProperty(Required = Required.Always)]
        public int Id;
        // 省略时保持该手柄的按键集合。
        public string[] Buttons;
        // 左右摇杆各两轴及左右扳机，省略时保持该手柄的轴值。
        public float[] Axes;
        // 当前是否有按键按住或轴未回中。
        internal bool Held => Buttons?.Length > 0 || (Axes != null && Array.Exists(Axes, value => value != 0));

        // 仅覆盖本次提供的部分，输入数组在投递后保持只读。
        internal void Merge(PadInput input)
        {
            Buttons = input.Buttons ?? Buttons;
            Axes = input.Axes ?? Axes;
        }

        // 在注册设备前检查手柄编号、按键及六轴快照。
        internal void Check()
        {
            if (Id < 1 || Id > MaxCount)
                throw new InvalidDataException($"手柄编号须为 1～{MaxCount}");
            if (Buttons == null && Axes == null)
                throw new InvalidDataException($"P{Id} 缺少按键或轴值");
            if (Buttons != null)
            {
                foreach (string name in Buttons)
                    Clip.Parse<GamepadButton>(name);
            }
            if (Axes == null)
                return;
            if (Axes.Length != 6)
                throw new InvalidDataException($"P{Id} 需要六个轴值");
            for (int i = 0, count = Axes.Length; i < count; i++)
            {
                float value = Axes[i];
                if (!(value >= (i < 4 ? -1 : 0) && value <= 1))
                    throw new InvalidDataException($"P{Id} 轴越界");
            }
        }
    }

    internal sealed class Batch
    {
        // 相对片段起点的微秒。
        public long TUs;
        // 本次改变的触点。
        public Contact[] Touches = Array.Empty<Contact>();
        // 非空时覆盖当前键盘快照。
        public string[] Keys;
        // 兼容原片段，顶层按键始终对应 P1。
        public string[] Buttons;
        // 兼容原片段，顶层六轴始终对应 P1。
        public float[] Axes;
        // 同一次输入更新内需要改变的各手柄。
        public PadInput[] Gamepads;
        // 轨道编辑与回放均需区分手柄批次和纯触摸移动。
        internal bool HasPadInput => Buttons != null || Axes != null || Gamepads?.Length > 0;

        // 将旧格式和显式编号统一为按手柄分开的变化。
        internal IEnumerable<PadInput> PadInputs()
        {
            if (Buttons != null || Axes != null)
                yield return new PadInput { Id = 1, Buttons = Buttons, Axes = Axes };
            if (Gamepads == null)
                yield break;
            foreach (var input in Gamepads)
                yield return input;
        }

        // 同批次每个手柄只能出现一次，避免两份状态按顺序互相覆盖。
        internal void CheckPads()
        {
            if (Gamepads?.Length > PadInput.MaxCount)
                throw new InvalidDataException("手柄数量超限");
            int seen = 0;
            foreach (var input in PadInputs())
            {
                if (input == null)
                    throw new InvalidDataException("手柄输入不能为空");
                input.Check();
                int bit = 1 << (input.Id - 1);
                if ((seen & bit) != 0)
                    throw new InvalidDataException($"同批次重复指定 P{input.Id}");
                seen |= bit;
            }
        }

        // 累积各手柄的最后状态，供裁剪起点和任务终点检查共用。
        internal void MergePads(PadInput[] states)
        {
            if (!HasPadInput)
                return;
            foreach (var input in PadInputs())
            {
                var state = states[input.Id - 1] ??= new PadInput { Id = input.Id };
                state.Merge(input);
            }
        }
    }

    internal sealed class Clip
    {
        // 录制格式版本。
        public int Version = 1;
        // 片段显示名。
        public string Name = "Gesture";
        // 录制画幅宽高。
        public int[] SourceSize;
        // 完整时间线。
        public List<Batch> Batches = new List<Batch>();

        // 保留选定时间段，补回起点的按压和终点未释放的触点。
        internal Clip Trim(long start, long end)
        {
            Check();
            if (start < 0 || end <= start || end > 3600000000L)
                throw new InvalidDataException("请设置有效的起点、终点毫秒数");
            var result = new Clip { Name = Name, SourceSize = SourceSize };
            var active = DictionaryPool<int, Contact>.Get();
            try
            {
                var initial = new Batch();
                var pads = new PadInput[PadInput.MaxCount];
                bool started = false;
                foreach (var batch in Batches)
                {
                    if (batch.TUs > end)
                        break;
                    if (batch.TUs <= start)
                    {
                        initial.Keys = batch.Keys ?? initial.Keys;
                        batch.MergePads(pads);
                    }
                    else
                    {
                        if (!started)
                        {
                            initial.Touches = Boundary(active, "began");
                            result.Batches.Add(initial);
                            started = true;
                        }
                        result.Batches.Add(new Batch
                        {
                            TUs = batch.TUs - start, Touches = batch.Touches, Keys = batch.Keys,
                            Buttons = batch.Buttons, Axes = batch.Axes, Gamepads = batch.Gamepads
                        });
                    }
                    foreach (var touch in batch.Touches)
                    {
                        if (touch.Phase == "ended" || touch.Phase == "canceled")
                            active.Remove(touch.Id);
                        else
                            active[touch.Id] = touch;
                    }
                }
                if (!started)
                {
                    initial.Touches = Boundary(active, "began");
                    result.Batches.Add(initial);
                }
                // P1 仍以原有格式导出，单手柄片段无需增加新字段。
                var primary = pads[0];
                initial.Buttons = primary?.Buttons;
                initial.Axes = primary?.Axes;
                var others = pads
                    .Skip(1)
                    .Where(pad => pad != null)
                    .ToArray();
                if (others.Length > 0)
                    initial.Gamepads = others;
                result.Batches.Add(new Batch { TUs = end - start, Touches = Boundary(active, "ended") });
                result.Check();
                return result;
            }
            finally
            {
                DictionaryPool<int, Contact>.Release(active);
            }
        }

        // 用切点前的最后一个采样位置创建边界事件。
        private static Contact[] Boundary(Dictionary<int, Contact> active, string phase) => active.Values
            .Select(t => new Contact { Id = t.Id, X = t.X, Y = t.Y, Phase = phase })
            .ToArray();

        // 将选中手指的相邻关键点按约 60 Hz 线性补点。
        internal Clip Interpolate(int id)
        {
            Check();
            var result = Files.Read<Clip>(Files.Json(this));
            long previous = 0;
            Contact from = null;
            foreach (var batch in Batches)
            {
                foreach (var touch in batch.Touches)
                {
                    if (touch.Id != id)
                        continue;
                    if (from != null && (touch.X != from.X || touch.Y != from.Y))
                    {
                        for (long time = previous + 16667; time < batch.TUs; time += 16667)
                        {
                            if (result.Batches.Count >= 100000)
                                throw new InvalidDataException("补点后超过片段上限");
                            float ratio = (time - previous) / (float)(batch.TUs - previous);
                            var point = new Contact
                            {
                                Id = id, Phase = "moved", X = from.X + (touch.X - from.X) * ratio,
                                Y = from.Y + (touch.Y - from.Y) * ratio
                            };
                            result.Batches.Add(new Batch { TUs = time, Touches = new[] { point } });
                        }
                    }
                    previous = batch.TUs;
                    from = touch.Phase == "ended" || touch.Phase == "canceled" ? null : touch;
                }
            }
            result.Batches = result.Batches.OrderBy(b => b.TUs).ToList();
            result.Check();
            return result;
        }

        // 在发送首个事件前验证全部批次。
        public void Check(int capacity = 10, bool complete = true)
        {
            if (Version != 1 || Batches.Count == 0 || Batches.Count > 100000)
                throw new InvalidDataException("片段版本或长度无效");
            if (SourceSize != null && (SourceSize.Length != 2 || SourceSize[0] < 1 || SourceSize[1] < 1))
                throw new InvalidDataException("录制画幅无效");
            var active = HashSetPool<int>.Get();
            try
            {
                long previous = -1;
                foreach (var batch in Batches)
                {
                    if (batch == null)
                        throw new InvalidDataException("批次不能为空");
                    if (batch.TUs < 0 || batch.TUs < previous || batch.TUs > 3600000000L)
                        throw new InvalidDataException($"时间越界 {batch.TUs}");
                    previous = batch.TUs;
                    if (batch.Keys != null)
                        foreach (var key in batch.Keys)
                            Parse<Key>(key);
                    if (batch.HasPadInput)
                        batch.CheckPads();
                    foreach (var touch in batch.Touches)
                    {
                        int id = touch.Id;
                        // 每个触点必须落在有效画幅内，且阶段与活动指集合一致。
                        if (id <= 0 || !(touch.X >= 0 && touch.X <= 1 && touch.Y >= 0 && touch.Y <= 1)
                            || !Transition(active, id, touch.Phase) || active.Count > capacity)
                            throw new InvalidDataException($"{previous} μs 指 {id} 坐标、阶段或并发数无效");
                    }
                }
                if (complete && active.Count != 0)
                    throw new InvalidDataException("片段结束仍有触点按住");
            }
            finally
            {
                HashSetPool<int>.Release(active);
            }
        }

        // 维护多指生命周期。
        internal static bool Transition(HashSet<int> active, int id, string phase)
        {
            switch (phase)
            {
                case "began": return active.Add(id);
                case "moved": return active.Contains(id);
                case "ended":
                case "canceled": return active.Remove(id);
                default: return false;
            }
        }

        // 只接受有效枚举名称。
        internal static T Parse<T>(string name) where T : struct, Enum
        {
            if (name == "None" || string.IsNullOrEmpty(name) || !Enum.IsDefined(typeof(T), name))
                throw new InvalidDataException("未知键位 " + name);
            return Enum.Parse<T>(name);
        }
    }

    internal static class Files
    {
        // 个人配置目录。
        internal const string Folder = "UserSettings/TControl/";
        // 共享 JSON 契约。
        internal static readonly JsonSerializerSettings Settings = new JsonSerializerSettings
        {
            ContractResolver = new CamelCasePropertyNamesContractResolver(),
            NullValueHandling = NullValueHandling.Ignore,
            MissingMemberHandling = MissingMemberHandling.Error
        };

        // 生成可交换的配置文本。
        internal static string Json(object value) => JsonConvert.SerializeObject(value, Settings);

        // 读取配置并拒绝空结果。
        internal static T Read<T>(string json) where T : class =>
            JsonConvert.DeserializeObject<T>(json, Settings) ?? throw new InvalidDataException("空数据");

        // 验证键帽配置。
        internal static List<Cap> Layout(string json)
        {
            var caps = Read<List<Cap>>(json);
            ValidateLayout(caps);
            return caps;
        }

        // 在导入和提交前检查布局及键帽几何数据。
        internal static void ValidateLayout(List<Cap> caps)
        {
            if (caps.Any(cap => cap == null))
                throw new InvalidDataException("布局包含空键帽");
            if (caps.Count > 512 || caps.Select(c => c.Id).Distinct().Count() != caps.Count)
                throw new InvalidDataException("布局数量超限或 ID 重复");
            foreach (var cap in caps)
            {
                if (!float.IsFinite(cap.X) || !float.IsFinite(cap.Y) ||
                    !float.IsFinite(cap.W + cap.X) || !float.IsFinite(cap.H + cap.Y))
                {
                    throw new InvalidDataException("无效键帽位置或尺寸 " + cap.Label);
                }
                // 过滤不可见控件、异常连发周期和未知操作模式。
                if (string.IsNullOrWhiteSpace(cap.Id) || !(cap.W >= .5f && cap.H >= .5f)
                    || !new[] { "Hold", "Tap", "Toggle", "Repeat" }.Contains(cap.Mode)
                    || cap.PressMs < 1 || cap.GapMs < 1)
                    throw new InvalidDataException("无效键帽 " + cap.Label);
                if (string.IsNullOrWhiteSpace(cap.Keys))
                    throw new InvalidDataException("键位不能为空");
                foreach (var key in cap.Keys.Split('+'))
                    Clip.Parse<Key>(key);
            }
        }
    }
}
