using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace TControl
{
    internal sealed partial class TControlWindow : EditorWindow
    {
        // 主窗口模板的 GUID，用于兼容 Assets 和 Package Manager 安装路径。
        private const string WindowUxmlGuid = "5df9cc5339abcc94c8d4a044d8b91f6b";
        // 通过模板定位同目录下的输入布局和行模板。
        internal static string Root
        {
            get
            {
                string path = AssetDatabase.GUIDToAssetPath(WindowUxmlGuid);
                return path.Substring(0, path.LastIndexOf('/') + 1);
            }
        }
        // 按初始化顺序保留工作区，临时窗口关闭后恢复原有工作区。
        private static readonly List<TControlWindow> Windows = new();
        // 只访问已有窗口，查询不会自动打开工作区。
        internal static TControlWindow Current => Windows.Count == 0 ? null : Windows[^1];
        // 外部输入占用期间暂停手动输入，全部释放时清除。
        internal bool ExternalInput { get; set; }
        // 与窗口共用的输入驱动。
        internal Driver InputDriver => _driver;
        // 与窗口共用的设备录制器。
        internal Android Phone => _phone;
        // 当前片段及其轨道数据。
        internal Clip CurrentClip => _clip;
        // 当前键帽列表。
        internal IReadOnlyList<Cap> Caps => _caps;
        // 用于检测并发编辑的布局版本。
        internal int Revision => _revision;
        // 本窗口输入会话。
        private readonly Driver _driver = new();
        // 手机录制器。
        private readonly Android _phone = new();
        // 布局撤销历史。
        private readonly Stack<string> _undo = new();
        // 重做历史。
        private readonly Stack<string> _redo = new();
        // 编辑中的片段。
        private Clip _clip = new();
        // 当前键盘。
        private List<Cap> _caps;
        // 正在编辑的键位。
        private Cap _selected;
        // 当前工具页。
        private int _tab;
        // 文本编辑模式。
        private bool _json;
        // 操作反馈。
        private string _note;
        // 布局修订号。
        private int _revision;
        // 页签名。
        private readonly string[] _tabs = { "keyboard", "pad", "touch" };
        // 工具栏名。
        private readonly string[] _panels = { "keys", "gamepad", "gesture" };
        // 默认工作布局。
        private const string LayoutFile = Files.Folder + "layout.json";
        // 最近片段。
        private const string ClipFile = Files.Folder + "last.json";
        private double Now => EditorApplication.timeSinceStartup;

        // 打开编辑器控制台。
        [MenuItem("Window/TControl")]
        public static void Open()
        {
            var window = GetWindow<TControlWindow>("TControl");
            window.minSize = new Vector2(780, 430);
            window.Show();
        }

        // 从模板读取固定控件。
        private T Field<T>(string name) where T : VisualElement => rootVisualElement.Q<T>(name);

        // 统一处理操作错误。
        private void Guard(Action action)
        {
            try
            {
                action();
            }
            catch (Exception error)
            {
                _note = error.Message;
                Stop();
            }
        }

        // 绑定模板按钮。
        private void Bind(string name, Action action) => Field<Button>(name).clicked += () => Guard(action);

        // 初始化布局与录制工作区。
        public void CreateGUI()
        {
            rootVisualElement.Clear();
            AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(Root + "TControl.uxml").CloneTree(rootVisualElement);
            Directory.CreateDirectory(Files.Folder);
            _caps = DefaultLayout();
            Guard(() =>
            {
                if (File.Exists(LayoutFile))
                    _caps = Files.Layout(File.ReadAllText(LayoutFile));
                if (File.Exists(ClipFile))
                    _clip = Files.Read<Clip>(File.ReadAllText(ClipFile));
            });
            Field<DropdownField>("mode").choices = new List<string> { "Hold", "Tap", "Toggle", "Repeat" };
            var library = Field<DropdownField>("library");
            library.choices = Enum.GetNames(typeof(UnityEngine.InputSystem.Key))
                .Where(key => key != "None" && !key.StartsWith("IME"))
                .ToList();
            library.value = "Space";
            Field<FloatField>("speed").value = 1;
            Field<Slider>("lt").RegisterValueChangedCallback(e => Guard(() => Trigger(4, e.newValue)));
            Field<Slider>("rt").RegisterValueChangedCallback(e => Guard(() => Trigger(5, e.newValue)));
            Field<Slider>("lt").RegisterCallback<PointerCaptureOutEvent>(_ => ReleaseTrigger(4));
            Field<Slider>("rt").RegisterCallback<PointerCaptureOutEvent>(_ => ReleaseTrigger(5));

            Field<RectField>("area").value = new Rect(0, 0, 1, 1);
            Field<TextField>("exe").value = EditorPrefs.GetString("TControl.Adb", "adb");
            Field<TextField>("exe").RegisterValueChangedCallback(e => EditorPrefs.SetString("TControl.Adb", e.newValue));
            Field<Toggle>("edit").RegisterValueChangedCallback(e =>
            {
                Stop();
                Show("properties", e.newValue);
                ResizeViews();
            });
            Field<Toggle>("lock").RegisterValueChangedCallback(_ => Stop());
            for (int i = 0, count = _tabs.Length; i < count; i++)
            {
                int index = i;
                Bind(_tabs[i], () => Tab(index));
            }
            Bind("stop", Stop);
            Bind("save", () => Save(true));
            Bind("load", () => Load(true));
            Bind("import", () => Load(false));
            Bind("export", () => Save(false));
            Bind("reset", () => Replace(DefaultLayout()));
            Bind("undo", () => History(_undo, _redo));
            Bind("redo", () => History(_redo, _undo));
            Bind("fit", () =>
            {
                _zoom = 1;
                _pan = Vector2.zero;
                ResizeViews();
            });
            Bind("add", () => Add(false));
            Bind("copy", () => Add(true));
            Bind("remove", () => Replace(_caps.Where(c => !_selection.Contains(c)).ToList()));
            Bind("alignX", () => Align(true));
            Bind("alignY", () => Align(false));
            Bind("apply", ApplyCap);
            Bind("clear", () =>
            {
                Stop();
                ReplaceClip(new Clip());
                _json = false;
                Field<Button>("json").text = "JSON";
                Tab(2);
            });
            Bind("play", StartPlayback);
            Bind("halt", Stop);
            Bind("undoTrack", UndoClip);
            Bind("json", EditJson);
            Bind("trim", () => SetClip(Files.Json(_clip.Trim(Field<IntegerField>("offset").value * 1000L,
                Field<IntegerField>("until").value * 1000L))));
            Bind("linear", () => SetClip(Files.Json(_clip.Interpolate(_selectedId))));
            Bind("move", () => Track("move"));
            Bind("clone", () => Track("clone"));
            Bind("delete", () => Track("delete"));
            Bind("list", () => Field<Label>("info").text = Android.Devices());
            Bind("probe", () =>
            {
                _phone.Probe(Field<TextField>("serial").value.Trim());
                Field<IntegerField>("rotation").value = _phone.Rotation;
                Field<Label>("info").text = $"{_phone.Node}   {_phone.W} × {_phone.H}   {_phone.Capacity} 指";
            });
            Bind("match", () => _phone.MatchView(false));
            Bind("restore", () => _phone.MatchView(true));
            Bind("record", () =>
            {
                Stop();
                _phone.Begin(_clip, Field<Toggle>("live").value, Field<IntegerField>("rotation").value,
                    Field<RectField>("area").value);
            });
            Bind("end", Stop);
            Bind("adb", () => Inspector(true));
            Bind("trackToggle", () => Inspector(false));
            Show("properties", false);
            Show("device", false);
            Inspector(false);
            SetupViews();
            SelectCap(_caps.FirstOrDefault());
            Tab(0);
            EditorApplication.playModeStateChanged += ModeChanged;
            EditorApplication.pauseStateChanged += Paused;
            EditorApplication.focusChanged += FocusChanged;
            if (!Windows.Contains(this))
                Windows.Add(this);
        }

        // 松手后仅保留显式锁定的扳机值。
        private void ReleaseTrigger(int index)
        {
            if (_axes[index] > 0 && !Field<Toggle>("lock").value)
                Guard(() => Trigger(index, 0));
        }

        // 在同一右侧栏切换编辑工具和真机录制。
        private void Inspector(bool adb)
        {
            if (adb && _json)
                EditJson();
            Show("device", adb);
            Show("tracks", !adb);
            Field<Button>("trackToggle").EnableInClassList("on", !adb);
            Field<Button>("adb").EnableInClassList("on", adb);
            _note = adb ? "录制会覆盖当前片段并读取全屏触摸 · 恢复后请手动重选原预设" :
                "在黑屏内拖动叠录 · 拖动色条可移动轨道 · 点击刻度定位";
        }

        // 切换窗口工具页。
        private void Tab(int page)
        {
            if (_json && page != 2)
                EditJson();
            if (_tab != page)
            {
                _previewing = false;
                _stroke = null;
            }
            _tab = page;
            for (int i = 0, count = _tabs.Length; i < count; i++)
            {
                Field<Button>(_tabs[i]).EnableInClassList("on", page == i);
                Field<VisualElement>(_panels[i]).style.display = page == i ? DisplayStyle.Flex : DisplayStyle.None;
            }
            Field<TextField>("data").style.display = _json ? DisplayStyle.Flex : DisplayStyle.None;
            Show("board", page == 0);
            Show("padStage", page == 1);
            Show("phoneStage", page == 2 && !_json);
            ResizeViews();
            _note = page switch
            {
                0 => "编辑时拖动空白处框选 · 中键平移 · 滚轮缩放 · 键位可填 LeftShift+W · 自动保存",
                1 => "拖动摇杆 · 勾选锁定可组合输入 · 编辑模式仅预览，进入播放模式控制游戏",
                _ => "在黑屏内拖动叠录 · 拖动色条可移动轨道 · 点击刻度定位"
            };
        }

        // 读取随插件分发的紧凑布局。
        internal static List<Cap> DefaultLayout() =>
            Files.Layout(AssetDatabase.LoadAssetAtPath<TextAsset>(Root + "Compact98.json").text);

        // 将布局状态写入本机目录。
        private void Commit()
        {
            _revision++;
            RebuildKeys();
            File.WriteAllText(LayoutFile, Files.Json(_caps));
        }

        // 保存布局历史。
        private void SavePoint()
        {
            Stop();
            _undo.Push(Files.Json(_caps));
            _redo.Clear();
        }

        // 应用另一份布局。
        internal void Replace(List<Cap> caps)
        {
            SavePoint();
            _caps = caps;
            SelectCap(_caps.FirstOrDefault());
            Commit();
        }

        // 恢复历史布局。
        private void History(Stack<string> from, Stack<string> to)
        {
            if (from.Count == 0)
                return;
            Stop();
            to.Push(Files.Json(_caps));
            _caps = Files.Layout(from.Pop());
            SelectCap(_caps.FirstOrDefault());
            Commit();
        }

        // 更新属性区。
        private void SelectCap(Cap cap, bool preserve = false)
        {
            if (!preserve)
                _selection.Clear();
            _selected = cap;
            if (cap == null)
                return;
            _selection.Add(cap);
            Field<TextField>("label").value = cap.Label;
            Field<TextField>("binding").value = cap.Keys;
            Field<DropdownField>("mode").value = cap.Mode;
            Field<FloatField>("w").value = cap.W;
            Field<FloatField>("h").value = cap.H;
            Field<IntegerField>("press").value = cap.PressMs;
            Field<IntegerField>("gap").value = cap.GapMs;
        }

        // 复制或添加键帽。
        private void Add(bool copy)
        {
            Field<Toggle>("edit").value = true;
            string key = Field<DropdownField>("library").value;
            var cap = copy && _selected != null ? Files.Read<Cap>(Files.Json(_selected))
                : new Cap { Keys = key, Label = key, Y = 6.5f };
            cap.Id = Guid.NewGuid().ToString("N");
            if (copy)
                cap.X += 1;
            else
                while (_caps.Any(c => c.Y == cap.Y && c.X == cap.X))
                    cap.X++;
            SavePoint();
            _caps.Add(cap);
            SelectCap(cap);
            Commit();
        }

        // 在副本上验证后替换选中键。
        private void ApplyCap()
        {
            if (_selected == null)
                return;
            var next = Files.Layout(Files.Json(_caps));
            var cap = next[_caps.IndexOf(_selected)];
            cap.Label = Field<TextField>("label").value;
            cap.Keys = Field<TextField>("binding").value;
            cap.Mode = Field<DropdownField>("mode").value;
            cap.W = Field<FloatField>("w").value;
            cap.H = Field<FloatField>("h").value;
            cap.PressMs = Field<IntegerField>("press").value;
            cap.GapMs = Field<IntegerField>("gap").value;
            Files.Layout(Files.Json(next));
            Replace(next);
            SelectCap(cap);
        }

        // 通过本机对话框导出。
        private void Save(bool layout)
        {
            if (!layout)
                _clip.Check();
            string path = EditorUtility.SaveFilePanel("保存", "", layout ? "layout" : "clip", "json");
            if (!string.IsNullOrEmpty(path))
                File.WriteAllText(path, layout ? Files.Json(_caps) : Files.Json(_clip));
        }

        // 导入本机配置。
        private void Load(bool layout)
        {
            string path = EditorUtility.OpenFilePanel("导入", "", "json");
            if (string.IsNullOrEmpty(path))
                return;
            string json = File.ReadAllText(path);
            if (layout)
                Replace(Files.Layout(json));
            else
                SetClip(json);
        }

        // 更新完整片段。
        internal void SetClip(string json)
        {
            var next = Files.Read<Clip>(json);
            next.Check();
            ReplaceClip(next);
        }

        // 进入或提交关键点编辑。
        private void EditJson()
        {
            var data = Field<TextField>("data");
            if (_json)
                SetClip(data.value);
            else
                data.value = JObject.Parse(Files.Json(_clip)).ToString();
            _json = !_json;
            Field<Button>("json").text = _json ? "应用" : "JSON";
            Tab(2);
        }

        // 结束控制，释放临时状态。
        internal void Stop()
        {
            _previewing = false;
            _driver.Stop();
            _held.Clear();
            _last = "";

            _buttons.Clear();
            _highlightUntil.Clear();
            _axes = new float[6];
            _drag = null;
            _marquee = false;
            if (_board?.panel != null)
                Show("marquee", false);
            _stroke = null;
            _screen?.MarkDirtyRepaint();
            _panning = false;
            ExternalInput = false;
            _phone.End(_clip);
        }

        // 播放切换前释放所有输入。
        private void ModeChanged(PlayModeStateChange state) => Stop();

        // 暂停后要求重新执行。
        private void Paused(PauseState state) => Stop();

        // 编辑器失去前台时急停。
        private void FocusChanged(bool focused)
        {
            if (!focused)
                Stop();
        }

        // 关闭窗口或重载程序集时清理订阅。
        private void OnDisable()
        {
            Windows.Remove(this);
            EditorApplication.playModeStateChanged -= ModeChanged;
            EditorApplication.pauseStateChanged -= Paused;
            EditorApplication.focusChanged -= FocusChanged;
            Stop();
            if (_caps != null && Directory.Exists(Files.Folder))
                File.WriteAllText(ClipFile, Files.Json(_clip));
        }

        // 主线程处理录制和反馈。
        private void Update()
        {
            if (_caps == null)
                return;
            Guard(Tick);
        }

        // 刷新控制器状态。
        private void Tick()
        {
            _phone.Tick(_clip, _driver);
            Repeat();
            PlayModeWindow.GetRenderingResolution(out uint width, out uint height);
            string state = _driver.Result switch
            {
                "Idle" => "就绪",
                "Stopped" => "已停止",
                "Running" => "控制中",
                "Completed" => "已完成",
                _ => _driver.Result
            };
            Field<Label>("status").text = $"{width} × {height}   ·   {(ExternalInput ? "外部" : "本机")}   ·   " +
                $"{(_phone.Recording ? "录制中" : state)}   ·   {_driver.Fingers.Count} 指";
            Field<Label>("note").text = _note;
            RefreshView(width, height);
        }
    }
}
