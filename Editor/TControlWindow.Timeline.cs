using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace TControl
{
    internal sealed partial class TControlWindow
    {
        private sealed class Lane
        {
            // 可选择的轨道行。
            internal VisualElement Root;
            // 可拖动的时间范围条。
            internal VisualElement Span;
            // 屏幕上的手指标识。
            internal Label Pin;
            // 触点首次出现微秒。
            internal long First;
            // 触点最后出现微秒。
            internal long Last;
            // 当前预览位置。
            internal Vector2 Location;
        }

        // 实际手指编号与控件的映射。
        private readonly Dictionary<int, Lane> _rows = new();
        // 下拉框顺序。
        private readonly List<int> _ids = new();
        // 下拉框显示项。
        private readonly List<string> _choices = new();
        // 动态时间轨道和指号模板。
        private VisualTreeAsset _laneTemplate;
        // 上一次绘制的片段引用。
        private Clip _shownClip;
        // 用于检测手机新增批次。
        private int _shownCount = -1;
        // 缓存最近刷新过的指号和时间，暂停时不重复扫描整段轨迹。
        private long _shownTime = -1;
        // 上一次绘制的手指编号。
        private int _drawnId;
        // 正在编辑的指号。
        private int _selectedId = 1;
        // 正在拖动的轨道，零表示未拖动。
        private int _movingId;
        // 按下位置，单位为局部像素。
        private float _dragStart;
        // 拖动时预览的偏移量。
        private long _dragUs;
        // 编辑器内的离线播放状态。
        private bool _previewing;
        // 预览时钟起点。
        private double _previewStart;
        // 开始时的播放速度。
        private float _previewRate;
        // 保存最近一次编辑前的完整片段。
        private Clip _undoClip;
        // 时间轴可用宽度。
        private float _trackWidth;
        // 为手指名称保留的像素宽度。
        private const float TrackLeft = 92;

        // 将预览画幅、右侧指号和时间刻度联动。
        private void SetupTimeline()
        {
            _shownClip = null;
            _laneTemplate = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(Root + "Track.uxml");
            Field<VisualElement>("phoneStage").RegisterCallback<GeometryChangedEvent>(_ => ResizeViews());
            Field<DropdownField>("finger").RegisterValueChangedCallback(_ =>
            {
                int index = Field<DropdownField>("finger").index;
                if (index >= 0 && index < _ids.Count)
                    _selectedId = _ids[index];
            });
            Field<Slider>("seek").RegisterValueChangedCallback(_ => _previewing = false);
            Capture(Field<VisualElement>("ruler"), (p, _) => Seek(p), Seek, Seek);
        }

        // 用绝对时间在轨道区域内定位。
        private void Seek(Vector2 point)
        {
            _previewing = false;
            Field<Slider>("seek").value = Mathf.Clamp01((point.x - TrackLeft) / _trackWidth);
        }

        // 录制、导入和编辑统一使用可撤销的替换。
        private void ReplaceClip(Clip next)
        {
            if (_phone.Recording)
                throw new InvalidOperationException("请先停止手机录制");
            _previewing = false;
            _undoClip = _clip;
            _clip = next;
            File.WriteAllText(ClipFile, Files.Json(next));
        }

        // 撤销上次轨道编辑。
        private void UndoClip()
        {
            if (_undoClip == null)
                return;
            ReplaceClip(_undoClip);
            _undoClip = null;
            _note = "已撤销上一次轨道编辑";
        }

        // 编辑模式只播放轨迹，播放模式沿用设备执行器。
        private void StartPlayback()
        {
            if (_phone.Recording)
                throw new InvalidOperationException("请先停止手机录制");
            if (_json)
                EditJson();
            if (_previewing || _driver.Playing)
            {
                Stop();
                return;
            }
            _clip.Check();
            float speed = Field<FloatField>("speed").value;
            if (!(speed >= .1f && speed <= 8))
                throw new ArgumentException("倍速范围 0.1～8");
            Stop();
            var seek = Field<Slider>("seek");
            if (EditorApplication.isPlaying && !EditorApplication.isPaused)
            {
                seek.SetValueWithoutNotify(0);
                _driver.Play(_clip, speed, Field<Toggle>("loop").value);
                return;
            }
            _previewing = true;
            _previewRate = speed;
            float start = seek.value >= .999f ? 0 : seek.value;
            _previewStart = Now - start * Duration / (1000000d * speed);
        }

        // 前两条轨道沿用设计稿的薄荷绿和琥珀色。
        private static Color TrackColor(int id) => id switch
        {
            1 => new Color(.48f, .95f, .74f),
            2 => new Color(1, .79f, .39f),
            _ => Color.HSVToRGB(id * .618f % 1, .55f, .95f)
        };

        // 按实际手指标识创建时间行和屏幕标记。
        private Lane CreateLane(int id, long time)
        {
            var tree = _laneTemplate.CloneTree();
            var lane = new Lane
            {
                Root = tree.Q<VisualElement>(className: "lane"),
                Span = tree.Q<VisualElement>("span"),
                Pin = tree.Q<Label>("pin"),
                First = time
            };
            var name = lane.Root.Q<Label>("trackName");
            var color = TrackColor(id);
            name.text = "手指 " + id;
            name.style.color = color;
            lane.Span.style.backgroundColor = color;
            lane.Pin.text = id.ToString();
            lane.Pin.style.color = color;
            lane.Pin.style.borderTopColor = color;
            lane.Pin.style.borderBottomColor = color;
            lane.Pin.style.borderLeftColor = color;
            lane.Pin.style.borderRightColor = color;
            Field<ScrollView>("lanes").Add(lane.Root);
            _screen.Add(lane.Pin);
            _ids.Add(id);
            _choices.Add(name.text);
            _rows.Add(id, lane);
            Capture(lane.Root, (p, _) =>
            {
                _selectedId = id;
                _previewing = false;
                if (!lane.Span.layout.Contains(p))
                {
                    if (p.x >= TrackLeft)
                        Seek(p);
                    return;
                }
                _movingId = id;
                _dragStart = p.x;
                _dragUs = 0;
            }, p =>
            {
                if (_movingId != id)
                    return;
                long delta = (long)((p.x - _dragStart) / _trackWidth * Duration);
                _dragUs = Math.Max(-lane.First, delta);
                _note = $"手指 {id}   偏移 {_dragUs / 1000} ms";
            }, _ =>
            {
                if (_movingId != id)
                    return;
                _movingId = 0;
                if (Math.Abs(_dragUs) >= 1000)
                    Track("move", _dragUs);
            });
            return lane;
        }

        // 同一片段的 ADB 增量只追加新批次。
        private void SyncTracks()
        {
            int count = _clip.Batches.Count;
            if (_shownClip == _clip && count == _shownCount)
                return;
            if (_shownClip != _clip || count < _shownCount)
            {
                foreach (var old in _rows.Values)
                {
                    old.Root.RemoveFromHierarchy();
                    old.Pin.RemoveFromHierarchy();
                }
                _rows.Clear();
                _choices.Clear();
                _ids.Clear();
                _movingId = 0;
                _shownCount = 0;
                _shownClip = _clip;
            }
            for (int i = _shownCount; i < count; i++)
            {
                var batch = _clip.Batches[i];
                foreach (var t in batch.Touches)
                {
                    if (!_rows.TryGetValue(t.Id, out var lane))
                        lane = CreateLane(t.Id, batch.TUs);
                    lane.Last = batch.TUs;
                }
            }
            _shownCount = count;
            _shownTime = -1;
            _screen.MarkDirtyRepaint();
            if (!_rows.ContainsKey(_selectedId) && _ids.Count > 0)
                _selectedId = _ids[0];
            var finger = Field<DropdownField>("finger");
            finger.choices = _choices;
            finger.SetEnabled(_ids.Count > 0);
            Show("empty", _ids.Count == 0);
            Field<IntegerField>("until").SetValueWithoutNotify((int)((Duration + 999) / 1000));
            var ticks = Field<VisualElement>("ticks");
            for (int i = 0, n = ticks.childCount; i < n; i++)
            {
                var label = (Label)ticks.ElementAt(i);
                label.text = (Duration * i / 4000000d).ToString("0.00");
            }
        }

        // 刷新拖动、时间线游标和预览触点位置。
        private void UpdateTimeline(uint width, uint height)
        {
            SyncTracks();
            _trackWidth = Mathf.Max(1, _timeline.contentRect.width - TrackLeft - 20);
            long duration = Duration;
            var seek = Field<Slider>("seek");
            if (_previewing)
            {
                double value = (Now - _previewStart) * 1000000 * _previewRate / duration;
                if (Field<Toggle>("loop").value)
                    value %= 1;
                else if (value >= 1)
                    _previewing = false;
                seek.SetValueWithoutNotify(Mathf.Clamp01((float)value));
            }
            if (_driver.Playing && _driver.Index > 0 && _driver.Index <= _clip.Batches.Count)
                seek.SetValueWithoutNotify(_clip.Batches[_driver.Index - 1].TUs / (float)duration);
            long time = (long)(seek.value * duration);
            Field<Button>("play").text = _previewing || _driver.Playing ? "■" : "▶";
            Field<Label>("clock").text = $"{time / 1e6:0.000} / {duration / 1e6:0.000} s";
            var size = _clip.SourceSize;
            Field<Label>("resolution").text = size == null ? $"{width} × {height}" : $"{size[0]} × {size[1]}";
            Field<Label>("modeHint").text = _phone.Recording ? "●  录制中" : $"共 {_rows.Count} 条轨道";
            Field<VisualElement>("cursor").style.left = TrackLeft + seek.value * _trackWidth;
            Field<Button>("undoTrack").SetEnabled(_undoClip != null);
            var selected = Field<DropdownField>("finger");
            selected.SetValueWithoutNotify(_rows.Count == 0 ? "尚未录制" : "手指 " + _selectedId);
            if (_drawnId != _selectedId || _stroke != null)
            {
                _drawnId = _selectedId;
                _screen.MarkDirtyRepaint();
            }
            if (_shownTime != time)
            {
                _shownTime = time;
                foreach (var batch in _clip.Batches)
                {
                    foreach (var t in batch.Touches)
                    {
                        var lane = _rows[t.Id];
                        if (batch.TUs == lane.First || batch.TUs <= time)
                            lane.Location = new Vector2(t.X, t.Y);
                    }
                }
            }
            foreach (var pair in _rows)
            {
                var lane = pair.Value;
                lane.Root.EnableInClassList("chosen", pair.Key == _selectedId);
                float start = (lane.First + (pair.Key == _movingId ? _dragUs : 0)) / (float)duration;
                lane.Span.style.left = TrackLeft + start * _trackWidth;
                lane.Span.style.width = Mathf.Max(5, (lane.Last - lane.First) * _trackWidth / duration);
                Vector2 position = lane.Location;
                if (_driver.Fingers.TryGetValue(pair.Key, out var touch))
                    position = new Vector2(touch.X, touch.Y);
                var point = Vector2.Scale(position, _screen.contentRect.size);
                lane.Pin.style.left = Mathf.Clamp(point.x - 12, 0, Mathf.Max(0, _screen.contentRect.width - 24));
                lane.Pin.style.top = Mathf.Clamp(point.y - 12, 0, Mathf.Max(0, _screen.contentRect.height - 24));
                lane.Pin.style.opacity = time >= lane.First && time <= lane.Last ? 1f : .7f;
            }
        }
    }
}
