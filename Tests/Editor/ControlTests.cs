using System;
using System.Collections;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace TControl.Tests
{
    public sealed class ControlTests
    {
        // 临时面板销毁时应恢复仍在使用的工作区，不能误报全部窗口已关闭。
        [Test]
        public void TemporaryWindowRestoresPreviousWorkspace()
        {
            var original = TControlWindow.Current;
            var first = ScriptableObject.CreateInstance<TControlWindow>();
            var second = ScriptableObject.CreateInstance<TControlWindow>();
            try
            {
                first.CreateGUI();
                second.CreateGUI();
                Assert.AreSame(second, TControlWindow.Current);
                UnityEngine.Object.DestroyImmediate(second);
                Assert.AreSame(first, TControlWindow.Current);
            }
            finally
            {
                if (second != null)
                    UnityEngine.Object.DestroyImmediate(second);
                UnityEngine.Object.DestroyImmediate(first);
            }
            Assert.AreSame(original, TControlWindow.Current);
        }

        // 检查预设键位唯一且不重叠。
        [Test]
        public void CompactLayout()
        {
            var layout = AssetDatabase.LoadAssetAtPath<TextAsset>(TControlWindow.Root + "Compact98.json");
            var caps = Files.Layout(layout.text);
            Assert.AreEqual(98, caps.Count);
            Assert.AreEqual(98, caps.Select(c => c.Keys).Distinct().Count());
            foreach (var cap in caps)
            {
                var rect = new Rect(cap.X, cap.Y, cap.W - .01f, cap.H - .01f);
                foreach (var other in caps)
                    if (other != cap)
                        Assert.IsFalse(rect.Overlaps(new Rect(other.X, other.Y, other.W - .01f, other.H - .01f)),
                            cap.Keys + " / " + other.Keys);
            }
        }

        // 核对编辑器模板和窗口关键控件。
        [Test]
        public void TemplateLoads()
        {
            var tree = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(TControlWindow.Root + "TControl.uxml").CloneTree();
            Assert.NotNull(tree.Q<RectField>("area"));
            Assert.NotNull(tree.Q<VisualElement>("canvas"));
            Assert.NotNull(tree.Q<VisualElement>("controller"));
            Assert.NotNull(tree.Q<VisualElement>("screen"));
            Assert.AreEqual(3, tree.Q<VisualElement>(className: "tabs").childCount);
            Assert.AreEqual(0, tree.Query<IMGUIContainer>().ToList().Count);
            var cap = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(TControlWindow.Root + "Keycap.uxml");
            Assert.NotNull(cap.CloneTree().Q<Label>("legend"));
            Assert.NotNull(tree.Q<Button>("stop"));
        }

        // 模拟协议 B 同步、单轴变化、异步抬指和槽位复用。
        [Test]
        public void PhoneTrace()
        {
            var reader = new TouchReader { Range = new[] { 10, 110, 20, 220 } };
            // 构造带时间戳的 getevent 行。
            Batch Feed(string value) => reader.Feed("[ 3.100000] " + value);
            Feed("0003 0039 00000000");
            Feed("0003 0035 0000003c");
            Feed("0003 0036 00000078");
            Feed("0003 002f 00000001");
            Feed("0003 0039 00000001");
            var start = Feed("0000 0000 00000000");
            Assert.AreEqual(2, start.Touches.Length);
            Feed("0003 0039 ffffffff");
            Assert.AreEqual(2, Feed("0000 0000 00000000").Touches.Single().Id);
            Feed("0003 002f 00000000");
            Feed("0003 0035 0000000a");
            var move = reader.Feed("[ 3.200000] 0000 0000 00000000");
            Assert.AreEqual(100000, move.TUs);
            Assert.AreEqual(.5f, move.Touches.Single().Y);
            Feed("0003 002f 00000001");
            Feed("0003 0039 00000002");
            Assert.AreEqual(3, Feed("0000 0000 00000000").Touches.Single().Id);
            Assert.Throws<IOException>(() => Feed("0000 0003 00000000"));
        }

        // 对四种方向校验相同原始角点。
        [TestCase(0, 0, 0)]
        [TestCase(1, 0, 1)]
        [TestCase(2, 1, 1)]
        [TestCase(3, 1, 0)]
        public void Rotation(int direction, int x, int y)
        {
            var reader = new TouchReader { Range = new[] { 0, 100, 0, 100 }, Rotation = direction };
            reader.Feed("[1.0] 0003 0039 00000001");
            var contact = reader.Feed("[1.0] 0000 0000 00000000").Touches.Single();
            Assert.AreEqual(x, contact.X);
            Assert.AreEqual(y, contact.Y);
        }

        // 拒绝无效触点和不完整片段。
        [Test]
        public void ValidateBeforeSending()
        {
            var clip = new Clip();
            var touch = new Contact { Id = 1, Phase = "moved" };
            clip.Batches.Add(new Batch { Touches = new[] { touch } });
            Assert.Throws<InvalidDataException>(() => clip.Check());
            touch.Phase = "began";
            Assert.Throws<InvalidDataException>(() => clip.Check());
            clip.Check(1, false);
            touch.X = float.NaN;
            Assert.Throws<InvalidDataException>(() => clip.Check(1, false));
        }

        // 验证部分裁剪可独立回放且不修改原数据。
        [Test]
        public void TrimInterpolatedTrack()
        {
            var clip = new Clip();
            clip.Batches.Add(new Batch { Touches = new[] { new Contact { Id = 1, Phase = "began" } } });
            clip.Batches.Add(new Batch
            {
                TUs = 100000, Touches = new[] { new Contact { Id = 1, X = 1, Phase = "ended" } }
            });
            var trimmed = clip.Interpolate(1).Trim(20000, 80000);
            Assert.AreEqual(2, clip.Batches.Count);
            Assert.AreEqual(60000, trimmed.Batches.Last().TUs);
            Assert.AreEqual("began", trimmed.Batches.First().Touches.Single().Phase);
            Assert.AreEqual("ended", trimmed.Batches.Last().Touches.Single().Phase);
            Assert.AreEqual(.5f, trimmed.Batches[2].Touches.Single().X, .001f);
        }

        // 旧格式 P1 和带编号的输入可混用，裁剪要分别合并同一手柄的按键与轴。
        [Test]
        public void TrimKeepsIndependentPadSnapshots()
        {
            var clip = Files.Read<Clip>(@"{'batches':[
                {'buttons':['South'],'gamepads':[{'id':2,'axes':[-1,0,0,0,0,0.5]}]},
                {'tUs':10,'gamepads':[{'id':1,'axes':[1,0,0,0,0,0]},{'id':2,'buttons':['East']}]},
                {'tUs':30,'gamepads':[{'id':2,'buttons':[]}]}
            ]}");
            var trimmed = clip.Trim(20, 40);
            var copy = Files.Read<Clip>(Files.Json(trimmed));
            copy.Check();
            var start = copy.Batches[0];
            CollectionAssert.AreEqual(new[] { "South" }, start.Buttons);
            Assert.AreEqual(1, start.Axes[0]);
            var second = start.Gamepads.Single();
            Assert.AreEqual(2, second.Id);
            CollectionAssert.AreEqual(new[] { "East" }, second.Buttons);
            Assert.AreEqual(-1, second.Axes[0]);
            Assert.AreEqual(.5f, second.Axes[5]);
            var release = copy.Batches[1];
            Assert.AreEqual(10, release.TUs);
            var change = release.Gamepads.Single();
            CollectionAssert.IsEmpty(change.Buttons);
            var original = clip.Batches[0];
            Assert.IsNull(original.Axes);
            Assert.IsNull(original.Gamepads.Single().Buttons);
        }

        // 任一手柄无效时整批拒绝，旧字段不能与显式 P1 争用同一设备。
        [TestCase("{'gamepads':[null]}")]
        [TestCase("{'gamepads':[{'id':0,'buttons':[]}]}")]
        [TestCase("{'gamepads':[{'id':5,'buttons':[]}]}")]
        [TestCase("{'gamepads':[{'id':2}]}")]
        [TestCase("{'gamepads':[{'id':2,'buttons':['BadButton']}]}")]
        [TestCase("{'gamepads':[{'id':3,'axes':[0,0,0,0,0,-1]}]}")]
        [TestCase("{'gamepads':[{'id':4,'axes':[0,0]}]}")]
        [TestCase("{'gamepads':[{'id':2,'buttons':[]},{'id':2,'buttons':[]}]}")]
        [TestCase("{'buttons':[],'gamepads':[{'id':1,'axes':[0,0,0,0,0,0]}]}")]
        public void InvalidPadRejectsWholeBatch(string json)
        {
            var driver = new Driver();
            var batch = Files.Read<Batch>(json);
            Assert.Throws<InvalidDataException>(() => driver.Send(batch));
            Assert.IsFalse(driver.Active);
            CollectionAssert.IsEmpty(driver.Gamepads);
        }

        // 从编辑器窗口发送真实鼠标事件，包括捕获后的拖动与释放。
        private static void Pointer(TControlWindow window, string name, EventType type, float dx = 0, float dy = 0)
        {
            var bounds = window.rootVisualElement.Q(name).worldBound;
            Assert.Greater(bounds.width, 0, name);
            window.SendEvent(new Event
            {
                type = type, button = 0, clickCount = 1,
                mousePosition = bounds.center + new Vector2(dx, dy) * bounds.width
            });
        }

        // 向窗口发送位置明确的键盘画布手势。
        private static void KeyboardPointer(TControlWindow window, EventType type, Vector2 position)
        {
            window.SendEvent(new Event { type = type, button = 0, clickCount = 1, mousePosition = position });
        }

        // 键盘编辑中的单击、取消和拖移分别验证历史边界，并恢复测试前的工作布局。
        [UnityTest]
        public IEnumerator KeyboardEditsCommitOnceAndCanBeUndone()
        {
            string path = Files.Folder + "layout.json";
            string original = File.Exists(path) ? File.ReadAllText(path) : null;
            var window = ScriptableObject.CreateInstance<TControlWindow>();
            try
            {
                window.position = new Rect(130, 130, 1000, 650);
                window.ShowUtility();
                yield return null;
                var root = window.rootVisualElement;
                Click("edit");
                window.Replace(TControlWindow.DefaultLayout());
                yield return null;
                var keys = root.Query<Label>(className: "keycap").ToList();
                var key = keys.First(item => item.text == "Esc");
                Vector2 center = key.worldBound.center;
                int revision = window.Revision;
                KeyboardPointer(window, EventType.MouseDown, center);
                KeyboardPointer(window, EventType.MouseUp, center);
                Assert.AreEqual(revision, window.Revision);
                Assert.AreEqual("已选 1 键", root.Q<Label>("selection-count").text);

                float start = window.Caps.First(cap => cap.Id == "Escape").X;
                Vector2 target = center + Vector2.one * 42;
                KeyboardPointer(window, EventType.MouseDown, center);
                KeyboardPointer(window, EventType.MouseDrag, target);
                Assert.AreEqual(start, window.Caps.First(cap => cap.Id == "Escape").X);
                window.SendEvent(new Event { type = EventType.KeyDown, keyCode = KeyCode.Escape });
                KeyboardPointer(window, EventType.MouseUp, target);
                Assert.AreEqual(revision, window.Revision);
                yield return null;

                KeyboardPointer(window, EventType.MouseDown, center);
                KeyboardPointer(window, EventType.MouseDrag, target);
                KeyboardPointer(window, EventType.MouseUp, target);
                Assert.AreEqual(revision + 1, window.Revision);
                float moved = window.Caps.First(cap => cap.Id == "Escape").X;
                Assert.Greater(moved, start);

                Click("undo");
                Assert.AreEqual(start, window.Caps.First(cap => cap.Id == "Escape").X);
                Click("redo");
                Assert.AreEqual(moved, window.Caps.First(cap => cap.Id == "Escape").X);
                Assert.AreEqual("已选 1 键", root.Q<Label>("selection-count").text);
                var copyButton = root.Q<Button>("copy");
                root.Q<ScrollView>(className: "keyboard-form").ScrollTo(copyButton);
                yield return null;
                Click("copy");
                Assert.AreEqual(99, window.Caps.Count);
                Assert.AreEqual("已选 1 键", root.Q<Label>("selection-count").text);
                var added = window.Caps[98];
                var addedBounds = new Rect(added.X, added.Y, added.W, added.H);
                Assert.IsFalse(window.Caps.Take(98).Any(cap => addedBounds.Overlaps(new Rect(cap.X, cap.Y, cap.W, cap.H))));

                // 通过现有指针辅助方法点击布局命令。
                void Click(string name)
                {
                    Pointer(window, name, EventType.MouseDown);
                    Pointer(window, name, EventType.MouseUp);
                }
            }
            finally
            {
                window.Close();
                if (original == null)
                {
                    File.Delete(path);
                }
                else
                {
                    File.WriteAllText(path, original);
                }
            }
        }

        // 编辑模式下的面板预览应立即反馈，且不注册游戏设备。
        [UnityTest]
        public IEnumerator EditModePadFeedback()
        {
            yield return CheckPad(false);
        }

        // 用真实窗口切换手柄，检查锁定、死区、按键反馈与单独释放。
        [UnityTest]
        public IEnumerator PadSelectorsPreserveIndependentLocks()
        {
            int originalCount = Gamepad.all.Count;
            var window = ScriptableObject.CreateInstance<TControlWindow>();
            try
            {
                window.position = new Rect(160, 160, 780, 480);
                window.ShowPopup();
                window.Focus();
                var root = window.rootVisualElement;
                for (int i = 0; i < 60 && !(root.Q("pad")?.worldBound.width > 0); i++)
                    yield return null;
                Click("pad");
                for (int i = 0; i < 60 && !(root.Q("South").worldBound.width > 0); i++)
                    yield return null;
                var locked = root.Q<Toggle>("lock");
                var dead = root.Q<Slider>("dead");
                var lt = root.Q<Slider>("lt");
                locked.value = true;
                dead.value = .25f;
                lt.value = .65f;
                Click("South");
                Click("pad-2");
                Assert.IsFalse(locked.value);
                Assert.AreEqual(.12f, dead.value, .001f);
                Assert.AreEqual(0, lt.value);
                Assert.IsFalse(root.Q("South").ClassListContains("down"));
                Assert.IsTrue(root.Q("pad-1").ClassListContains("held"));
                locked.value = true;
                Click("East");
                Click("pad-1");
                Assert.IsTrue(locked.value);
                Assert.AreEqual(.25f, dead.value, .001f);
                Assert.AreEqual(.65f, lt.value, .001f);
                Assert.IsTrue(root.Q("South").ClassListContains("down"));
                Assert.IsFalse(root.Q("East").ClassListContains("down"));
                Click("release-pad");
                Assert.IsFalse(root.Q("pad-1").ClassListContains("held"));
                Assert.AreEqual(0, lt.value);
                Click("pad-2");
                Assert.IsTrue(root.Q("East").ClassListContains("down"));
                locked.value = false;
                Assert.IsFalse(root.Q("East").ClassListContains("down"));
                Click("pad-4");
                locked.value = true;
                Click("North");
                Click("stop");
                Assert.IsFalse(root.Q("pad-4").ClassListContains("held"));
                Assert.AreEqual(originalCount, Gamepad.all.Count);

                // 通过窗口的按下与抬起事件驱动实际控件。
                void Click(string name)
                {
                    Pointer(window, name, EventType.MouseDown);
                    Pointer(window, name, EventType.MouseUp);
                }
            }
            finally
            {
                window.Close();
            }
        }

        // 检查面板图形、真实按压和游戏输入三者保持一致。
        private static IEnumerator CheckPad(bool playing)
        {
            var window = ScriptableObject.CreateInstance<TControlWindow>();
            var original = Gamepad.current;
            bool sawPress = false;
            bool sawRelease = false;
            bool sawMove = false;
            bool centered = false;
            // 在游戏缓冲区中采样，避免读到编辑器自己的空输入。
            void ObservePad()
            {
                var pad = Gamepad.current;
                if (pad == null || pad == original)
                    return;
                if (UnityEngine.InputSystem.LowLevel.InputState.currentUpdateType ==
                    UnityEngine.InputSystem.LowLevel.InputUpdateType.Editor)
                    return;
                sawPress |= pad.buttonSouth.isPressed;
                sawRelease |= sawPress && !pad.buttonSouth.isPressed;
                var axis = pad.leftStick.ReadValue();
                sawMove |= axis.x > .5f && axis.y > .2f;
                centered |= sawMove && axis.sqrMagnitude < .001f;
            }
            InputSystem.onAfterUpdate += ObservePad;
            try
            {
                window.position = new Rect(160, 160, 1000, 520);
                window.ShowPopup();
                window.Focus();
                var root = window.rootVisualElement;
                for (int i = 0; i < 60 && !(root.Q("pad")?.worldBound.width > 0); i++)
                    yield return null;
                Pointer(window, "pad", EventType.MouseDown);
                Pointer(window, "pad", EventType.MouseUp);
                for (int i = 0; i < 60 && !(root.Q("South").worldBound.width > 0); i++)
                    yield return null;
                Pointer(window, "South", EventType.MouseDown);
                yield return null;
                if (playing)
                {
                    for (int i = 0; i < 45 && !sawPress; i++)
                        yield return null;
                    Assert.IsTrue(sawPress,
                        $"输入检查 {root.Q<Label>("status").text} {root.Q<Label>("note").text} " +
                        $"play={EditorApplication.isPlaying} pause={EditorApplication.isPaused} current={Gamepad.current}");
                }
                Assert.IsTrue(root.Q("South").ClassListContains("down"));
                Pointer(window, "South", EventType.MouseUp);
                Pointer(window, "stick0", EventType.MouseDown);
                Pointer(window, "stick0", EventType.MouseDrag, .42f, -.23f);
                yield return null;
                var socket = root.Q("stick0");
                Assert.IsTrue(socket.ClassListContains("engaged"));
                Assert.Greater(socket.Q("thumb").style.left.value.value, 30);
                Pointer(window, "stick0", EventType.MouseUp, .42f, -.23f);
                Assert.IsFalse(socket.ClassListContains("engaged"));
                Assert.AreEqual(14, socket.Q("thumb").style.left.value.value);
                double deadline = EditorApplication.timeSinceStartup + 2;
                while (EditorApplication.timeSinceStartup < deadline &&
                    (root.Q("South").ClassListContains("down") || (playing && !centered)))
                    yield return null;
                Assert.IsFalse(root.Q("South").ClassListContains("down"));
                if (playing)
                {
                    Assert.IsTrue(sawPress, "未读到 A 键按下");
                    Assert.IsTrue(sawRelease, "未读到 A 键释放");
                    Assert.IsTrue(sawMove, "未读到摇杆向右上移动");
                    Assert.IsTrue(centered, "摇杆未回中");
                }
                else
                {
                    Assert.AreSame(original, Gamepad.current);
                }
            }
            finally
            {
                InputSystem.onAfterUpdate -= ObservePad;
                window.Close();
            }
        }

        // 在真实游戏输入更新中核对多类设备并确保清理。
        [UnityTest]
        public IEnumerator DeviceRoundTrip()
        {
            yield return new EnterPlayMode();
            yield return CheckPad(true);
            yield return CheckPlayer();
            yield return CheckMultiplePads();
            yield return CheckPadPlaybackPanel();
            yield return new ExitPlayMode();
        }

        // 切到手柄页查看回放应保留控制权，并按实际投递的按键别名和扳机值显示。
        private static IEnumerator CheckPadPlaybackPanel()
        {
            var window = ScriptableObject.CreateInstance<TControlWindow>();
            try
            {
                window.position = new Rect(160, 160, 1000, 520);
                window.ShowPopup();
                window.Focus();
                var root = window.rootVisualElement;
                for (int i = 0; i < 60 && !(root.Q("pad")?.worldBound.width > 0); i++)
                    yield return null;
                var driver = window.InputDriver;
                var clip = Files.Read<Clip>(@"{'batches':[
                    {'gamepads':[{'id':2,'buttons':['A','RightTrigger'],'axes':[1,1,0,0,0,0]}]},
                    {'tUs':30000000,'gamepads':[{'id':2,'buttons':[],'axes':[0,0,0,0,0,0]}]}
                ]}");
                driver.Play(clip, 1, false);
                for (int i = 0; i < 60 && driver.ReadIndex == 0; i++)
                    yield return null;
                Assert.AreEqual(1, driver.ReadIndex, driver.Result);
                Assert.AreEqual(2, driver.Gamepads.Single().Id);
                CollectionAssert.IsEmpty(driver.Buttons);
                Pointer(window, "pad", EventType.MouseDown);
                Pointer(window, "pad", EventType.MouseUp);
                yield return null;
                Assert.IsFalse(root.Q("South").ClassListContains("down"));
                Assert.IsTrue(root.Q("pad-2").ClassListContains("held"));
                Pointer(window, "pad-2", EventType.MouseDown);
                Pointer(window, "pad-2", EventType.MouseUp);
                Assert.IsTrue(root.Q("South").ClassListContains("down"));
                Assert.AreEqual(1, root.Q<Slider>("rt").value);
                Assert.IsFalse(root.Q("release-pad").enabledInHierarchy);
                Assert.IsTrue(driver.Playing);
                Assert.IsNull(driver.FirstMismatch);
            }
            finally
            {
                window.Close();
            }
        }

        // 在同一次游戏更新内读四台设备，单独松键后核对回放和非自建设备的生命周期。
        private static IEnumerator CheckMultiplePads()
        {
            var driver = new Driver();
            var unrelated = InputSystem.AddDevice<Gamepad>();
            int originalCount = Gamepad.all.Count;
            bool simultaneous = false;
            bool independent = false;
            bool separateSticks = false;
            var down = Files.Read<Batch>(@"{
                'buttons':['South'],'axes':[1,0,0,0,0,0],
                'gamepads':[
                    {'id':2,'buttons':['East'],'axes':[-1,0,0,0,0,0.5]},
                    {'id':3,'buttons':['LeftTrigger']},
                    {'id':4,'buttons':['Start']}
                ]
            }");
            var release = Files.Read<Batch>("{'gamepads':[{'id':2,'buttons':[]}]}");
            try
            {
                driver.Send(down);
                Assert.AreEqual(originalCount + 4, Gamepad.all.Count);
                var first = Gamepad.all.Single(pad => pad.name == "TControlP1");
                var second = Gamepad.all.Single(pad => pad.name == "TControlP2");
                var third = Gamepad.all.Single(pad => pad.name == "TControlP3");
                var fourth = Gamepad.all.Single(pad => pad.name == "TControlP4");
                InputSystem.onAfterUpdate += Observe;
                try
                {
                    driver.Send(release);
                    driver.SendStick(1, new[] { .25f, 0, 0, 0, 0, 0 });
                    driver.SendStick(1, new[] { .75f, 0, 0, 0, 0, 0 });
                    driver.SendStick(2, new[] { -.5f, 0, 0, 0, 0, 0 });
                    for (int i = 0; i < 90 && driver.ReadIndex < 4; i++)
                        yield return null;
                    Assert.AreEqual(4, driver.ReadUpdates, driver.Result);
                    Assert.IsTrue(simultaneous, "四台设备未同时生效");
                    Assert.IsTrue(independent, "P2 松键影响了其他手柄或轴");
                    Assert.IsTrue(separateSticks, "连续摇杆采样跨手柄覆盖");
                    Assert.IsNull(driver.FirstMismatch);
                    Assert.AreEqual(4, driver.Gamepads.Count());
                }
                finally
                {
                    InputSystem.onAfterUpdate -= Observe;
                }

                driver.Stop();
                Assert.AreEqual(originalCount, Gamepad.all.Count);
                Assert.IsTrue(unrelated.added);
                CollectionAssert.IsEmpty(driver.Gamepads);
                CollectionAssert.IsEmpty(driver.Buttons);
                var clip = new Clip { Batches = { down, release } };
                driver.Play(clip, 1, false, () => true);
                for (int i = 0; i < 90 && driver.Active; i++)
                    yield return null;
                Assert.AreEqual("Completed", driver.Result);
                Assert.AreEqual(2, driver.ReadUpdates);
                Assert.IsNull(driver.FirstMismatch);
                Assert.AreEqual(originalCount, Gamepad.all.Count);
                Assert.IsTrue(unrelated.added);

                // 只从游戏缓冲读取，分别核对同帧投递、仅松键和摇杆合并。
                void Observe()
                {
                    if (UnityEngine.InputSystem.LowLevel.InputState.currentUpdateType ==
                        UnityEngine.InputSystem.LowLevel.InputUpdateType.Editor)
                    {
                        return;
                    }
                    // 两个摇杆方向相反，P2 仅释放按钮时四台设备的其他输入都应保持。
                    bool held = first.buttonSouth.isPressed && !second.buttonSouth.isPressed
                        && first.leftStick.x.ReadValue() > .9f && second.leftStick.x.ReadValue() < -.9f
                        && second.rightTrigger.ReadValue() == .5f && third.leftTrigger.isPressed
                        && fourth.startButton.isPressed;
                    if (driver.Index == 1)
                        simultaneous = held && second.buttonEast.isPressed;
                    if (driver.Index == 2)
                        independent = held && !second.buttonEast.isPressed;
                    if (driver.Index == 4)
                    {
                        // 两个手柄各自保留最后一次采样，任一手柄被覆盖都视为失败。
                        separateSticks = first.leftStick.ReadUnprocessedValue().x == .75f
                            && second.leftStick.ReadUnprocessedValue().x == -.5f;
                    }
                }
            }
            finally
            {
                driver.Stop();
                InputSystem.RemoveDevice(unrelated);
            }
        }

        // 在域重载完成后再创建捕获状态的测试协程。
        private static IEnumerator CheckPlayer()
        {
            var driver = new Driver();
            var route = InputSystem.settings.editorInputBehaviorInPlayMode;
            bool space = false;
            bool south = false;
            float trigger = 0;
            int contacts = -1;
            int updates = 0;
            // EditMode 协程在编辑器缓冲区恢复后继续，直接在玩家更新结束时采样。
            void Observe()
            {
                if (UnityEngine.InputSystem.LowLevel.InputState.currentUpdateType ==
                    UnityEngine.InputSystem.LowLevel.InputUpdateType.Editor)
                    return;
                if (driver.Index == 0)
                    return;
                space = Keyboard.current.spaceKey.isPressed;
                south = Gamepad.current.buttonSouth.isPressed;
                trigger = Gamepad.current.rightTrigger.ReadValue();
                contacts = Touchscreen.current.touches.Count(t => t.press.isPressed);
                updates++;
            }
            InputSystem.onAfterUpdate += Observe;
            try
            {
                driver.Send(new Batch
                {
                    Keys = new[] { "Space" }, Buttons = new[] { "South" },
                    Axes = new[] { .8f, 0, 0, 0, 0, .5f },
                    Touches = new[]
                    {
                        new Contact { Id = 1, X = .2f, Y = .7f, Phase = "began" },
                        new Contact { Id = 2, X = .8f, Y = .2f, Phase = "began" }
                    }
                });
                for (int i = 0; i < 60 && updates < 2; i++)
                    yield return null;
                Assert.AreEqual(1, driver.Index, driver.Result);
                Assert.GreaterOrEqual(updates, 2);
                Assert.IsTrue(space, Files.Json(driver.Receipts));
                Assert.IsTrue(south);
                Assert.AreEqual(.5f, trigger, .01f);
                Assert.AreEqual(2, contacts);
                driver.Send(new Batch
                {
                    Touches = new[] { new Contact { Id = 2, Phase = "ended", X = .8f, Y = .2f } }
                });
                for (int i = 0; i < 60 && driver.Index < 2; i++)
                    yield return null;
                Assert.AreEqual(1, contacts);
                var clip = new Clip();
                clip.Batches.Add(new Batch
                {
                    Touches = new[]
                    {
                        new Contact { Id = 1, X = .2f, Y = .7f, Phase = "began" },
                        new Contact { Id = 2, X = .8f, Y = .2f, Phase = "began" }
                    }
                });
                clip.Batches.Add(new Batch
                {
                    TUs = 100000,
                    Touches = new[] { new Contact { Id = 2, X = .5f, Y = .2f, Phase = "ended" } }
                });
                clip.Batches.Add(new Batch
                {
                    TUs = 150000,
                    Touches = new[] { new Contact { Id = 1, X = .2f, Y = .7f, Phase = "ended" } }
                });
                InputSystem.onAfterUpdate -= Observe;
                driver.Play(clip, 1, false);
                for (int i = 0; i < 240 && driver.Active; i++)
                    yield return null;
                Assert.AreEqual("Completed", driver.Result);
                Assert.IsFalse(driver.Active);
                Assert.AreEqual(route, InputSystem.settings.editorInputBehaviorInPlayMode);
                var reports = JArray.Parse(Files.Json(driver.Receipts));
                CollectionAssert.AreEqual(new[] { 2, 1, 0 }, reports.Select(r => r["contacts"].Count()));
                Assert.IsTrue(reports.All(r => (bool)r["matched"]));
            }
            finally
            {
                InputSystem.onAfterUpdate -= Observe;
                driver.Stop();
            }
            Assert.AreEqual(route, InputSystem.settings.editorInputBehaviorInPlayMode);
        }
    }
}
