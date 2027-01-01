using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace HarnessHub.Client.Controls;

/// <summary>Shared, font-independent 24-unit icons. The owning control supplies its accessible name.</summary>
public sealed class HubIcon : Control
{
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
        nameof(Kind), typeof(string), typeof(HubIcon),
        new FrameworkPropertyMetadata("More", FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly IReadOnlyDictionary<string, Geometry> Shapes = CreateShapes();

    static HubIcon()
    {
        WidthProperty.OverrideMetadata(typeof(HubIcon), new FrameworkPropertyMetadata(18d));
        HeightProperty.OverrideMetadata(typeof(HubIcon), new FrameworkPropertyMetadata(18d));
        FocusableProperty.OverrideMetadata(typeof(HubIcon), new FrameworkPropertyMetadata(false));
        IsHitTestVisibleProperty.OverrideMetadata(typeof(HubIcon), new FrameworkPropertyMetadata(false));
        ForegroundProperty.OverrideMetadata(typeof(HubIcon), new FrameworkPropertyMetadata(Brushes.Black,
            FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsRender));
    }

    public string Kind { get => (string)GetValue(KindProperty); set => SetValue(KindProperty, value); }

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        var size = Math.Min(ActualWidth, ActualHeight);
        if (size <= 0 || Foreground is null) return;
        var kind = Kind ?? "More";
        var shape = Shapes.TryGetValue(kind, out var found) ? found : Shapes["More"];
        drawing.PushTransform(new TranslateTransform((ActualWidth - size) / 2, (ActualHeight - size) / 2));
        drawing.PushTransform(new ScaleTransform(size / 24, size / 24));
        if (kind.Equals("LightningFast", StringComparison.OrdinalIgnoreCase)
            || kind.Equals("LightningUltrafast", StringComparison.OrdinalIgnoreCase))
        {
            drawing.DrawGeometry(Foreground, null, shape);
        }
        else
        {
            var pen = new Pen(Foreground, 1.7) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
            drawing.DrawGeometry(null, pen, shape);
        }
        drawing.Pop();
        drawing.Pop();
    }

    private static IReadOnlyDictionary<string, Geometry> CreateShapes()
    {
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Tag"] = "M 3 4 Q 3 3 4 3 H 12 L 21 12 Q 22.5 13.5 21 15 L 15 21 Q 13.5 22.5 12 21 L 3 12 Z M 9 8 A 1.4 1.4 0 1 1 6.2 8 A 1.4 1.4 0 1 1 9 8",
            ["Ticket"] = "M 3 5 H 21 V 9 A 3 3 0 0 0 21 15 V 19 H 3 V 15 A 3 3 0 0 0 3 9 Z M 15 5 V 7 M 15 11 V 13 M 15 17 V 19 M 8 12 H 11",
            ["IdCard"] = "M 4 4 H 20 Q 22 4 22 6 V 18 Q 22 20 20 20 H 4 Q 2 20 2 18 V 6 Q 2 4 4 4 Z M 10.6 10 A 2.2 2.2 0 1 1 6.2 10 A 2.2 2.2 0 1 1 10.6 10 M 5 16 Q 8.4 12 12 16 M 15 10 H 19 M 15 14 H 18",
            ["Note"] = "M 6 3 H 18 Q 20 3 20 5 V 14 L 13 21 H 6 Q 4 21 4 19 V 5 Q 4 3 6 3 Z M 13 21 V 16 Q 13 14 15 14 H 20 M 8 8 H 16 M 8 12 H 11",
            ["Clear"] = "M 21.5 12 A 9.5 9.5 0 1 1 2.5 12 A 9.5 9.5 0 1 1 21.5 12 M 9 9 L 15 15 M 15 9 L 9 15",
            ["Unlock"] = "M 6 10 H 18 Q 20 10 20 12 V 19 Q 20 21 18 21 H 6 Q 4 21 4 19 V 12 Q 4 10 6 10 Z M 7.5 10 V 7 A 4.5 4.5 0 0 1 16.5 6 M 12 14 V 17",
            ["Undo"] = "M 3 4 V 10 H 9 M 3 10 A 9 9 0 1 1 5 18",
            ["Search"] = "M 16 16 L 21 21 M 18 10.5 A 7.5 7.5 0 1 1 3 10.5 A 7.5 7.5 0 1 1 18 10.5",
            ["Add"] = "M 12 5 V 19 M 5 12 H 19",
            ["Send"] = "M 12 20 V 4 M 5 11 L 12 4 L 19 11",
            ["More"] = "M 4 12 H 4.2 M 12 12 H 12.2 M 20 12 H 20.2",
            ["Folder"] = "M 3 7 V 19 H 21 V 7 H 12 L 10 4 H 3 V 7 Z",
            ["Activity"] = "M 2 12 H 6 L 9 5 L 14 19 L 17 12 H 22",
            ["Broadcast"] = "M 13.7 12 A 1.7 1.7 0 1 1 10.3 12 A 1.7 1.7 0 1 1 13.7 12 M 8.5 8.5 A 5 5 0 0 0 8.5 15.5 M 15.5 8.5 A 5 5 0 0 1 15.5 15.5 M 5.5 5.5 A 9.2 9.2 0 0 0 5.5 18.5 M 18.5 5.5 A 9.2 9.2 0 0 1 18.5 18.5",
            ["BroadcastOff"] = "M 4 4 L 20 20 M 5.5 8.2 A 9.2 9.2 0 0 0 5.5 18.5 M 8.3 11.2 A 5 5 0 0 0 8.5 15.5 M 15.5 8.5 A 5 5 0 0 1 16.8 12.8 M 18.5 5.5 A 9.2 9.2 0 0 1 19.6 16.4",
            ["Calendar"] = "M 5 5 H 19 A 2 2 0 0 1 21 7 V 19 A 2 2 0 0 1 19 21 H 5 A 2 2 0 0 1 3 19 V 7 A 2 2 0 0 1 5 5 Z M 7 3 V 7 M 17 3 V 7 M 3 10 H 21",
            ["Clock"] = "M 21 12 A 9 9 0 1 1 3 12 A 9 9 0 1 1 21 12 M 12 6 V 12 L 16 14",
            ["Speedometer"] = "M 4 19 A 10 10 0 1 1 20 19 H 4 Z M 12 15 L 17 9 M 6 11 L 7 12 M 12 6 V 8",
            ["History"] = "M 3 4 V 10 H 9 M 3 10 A 9 9 0 1 1 5 18 M 12 7 V 12 L 16 14",
            ["Wallet"] = "M 20 8 H 5 A 2 2 0 0 1 5 4 H 18 V 8 M 3 6 V 18 Q 3 20 5 20 H 20 V 16 M 20 8 V 12 M 21 12 H 16 A 2 2 0 0 0 16 16 H 21 Z",
            ["Settings"] = "M 4 7 H 20 M 4 17 H 20 M 8 4 V 10 M 16 14 V 20",
            ["SettingsGear"] = "M 10.6 2 H 13.4 L 13.8 4.9 15.7 5.7 18.1 3.9 20.1 5.9 18.3 8.3 19.1 10.2 22 10.6 V 13.4 "
                + "L 19.1 13.8 18.3 15.7 20.1 18.1 18.1 20.1 15.7 18.3 13.8 19.1 13.4 22 H 10.6 "
                + "L 10.2 19.1 8.3 18.3 5.9 20.1 3.9 18.1 5.7 15.7 4.9 13.8 2 13.4 V 10.6 "
                + "L 4.9 10.2 5.7 8.3 3.9 5.9 5.9 3.9 8.3 5.7 10.2 4.9 Z M 15.2 12 A 3.2 3.2 0 1 1 8.8 12 A 3.2 3.2 0 1 1 15.2 12 Z",
            ["Gear"] = "M 15.2 12 A 3.2 3.2 0 1 1 8.8 12 A 3.2 3.2 0 1 1 15.2 12 M 12 2.8 V 5.2 M 12 18.8 V 21.2 M 2.8 12 H 5.2 M 18.8 12 H 21.2 M 5.5 5.5 L 7.2 7.2 M 16.8 16.8 L 18.5 18.5 M 18.5 5.5 L 16.8 7.2 M 7.2 16.8 L 5.5 18.5 M 19 12 A 7 7 0 1 1 5 12 A 7 7 0 1 1 19 12",
            ["Shield"] = "M 12 3 L 20 6 V 11 C 20 16 16 20 12 22 C 8 20 4 16 4 11 V 6 Z M 8 12 L 11 15 L 16 10",
            ["Key"] = "M 13 15.5 A 5.5 5.5 0 1 1 2 15.5 A 5.5 5.5 0 1 1 13 15.5 M 21 2 L 11.4 11.6 M 15.5 7.5 L 18.5 10.5 L 22 7 L 19 4",
            ["Close"] = "M 6 6 L 18 18 M 18 6 L 6 18",
            ["People"] = "M 14 7 A 4 4 0 1 1 6 7 A 4 4 0 1 1 14 7 M 3 21 V 18 C 3 12 17 12 17 18 V 21 M 18 4 C 23 5 23 10 18 11 M 19 14 C 22 15 22 18 22 21",
            ["PersonAdd"] = "M 13 7 A 4 4 0 1 1 5 7 A 4 4 0 1 1 13 7 M 2 21 V 18 C 2 12 16 12 16 18 V 21 M 19 6 V 13 M 15.5 9.5 H 22.5",
            ["Moon"] = "M 20.8 14 A 9 9 0 0 1 9.8 3 A 9.2 9.2 0 1 0 20.8 14 Z",
            ["Sun"] = "M 17 12 A 5 5 0 1 1 7 12 A 5 5 0 1 1 17 12 M 12 2 V 4 M 12 20 V 22 M 2 12 H 4 M 20 12 H 22 M 5 5 L 6.5 6.5 M 17.5 17.5 L 19 19 M 5 19 L 6.5 17.5 M 17.5 6.5 L 19 5",
            ["Person"] = "M 16 7 A 4 4 0 1 1 8 7 A 4 4 0 1 1 16 7 M 5 21 V 18 C 5 12 19 12 19 18 V 21",
            ["PopOut"] = "M 14 3 H 21 V 10 M 21 3 L 11 13 M 10 5 H 4 V 20 H 19 V 14",
            ["Tasks"] = "M 9 5 H 21 M 9 12 H 21 M 9 19 H 21 M 2 5 L 4 7 L 7 3 M 2 12 L 4 14 L 7 10 M 3 19 H 5",
            ["Extensions"] = "M 4 4 H 10 V 10 H 4 Z M 14 4 H 20 V 10 H 14 Z M 4 14 H 10 V 20 H 4 Z M 14 17 H 21 M 17.5 13.5 V 20.5",
            ["Token"] = "M 12 2 L 21 7 V 17 L 12 22 L 3 17 V 7 Z M 3 7 L 12 12 L 21 7 M 12 12 V 22",
            // 缓存：圆柱形存储，和立方体形的 Token 区分开。
            ["Cache"] = "M 4 7 C 4 5 8 3.5 12 3.5 C 16 3.5 20 5 20 7 V 17 C 20 19 16 20.5 12 20.5 C 8 20.5 4 19 4 17 Z M 4 7 C 4 9 8 10.5 12 10.5 C 16 10.5 20 9 20 7 M 4 12 C 4 14 8 15.5 12 15.5 C 16 15.5 20 14 20 12",
            ["BarChart"] = "M 4 20 H 20 M 6 20 V 13 H 9 V 20 M 11 20 V 6 H 14 V 20 M 16 20 V 10 H 19 V 20",
            ["Cost"] = "M 21 12 A 9 9 0 1 1 3 12 A 9 9 0 1 1 21 12 M 15 8 H 10 A 2 2 0 0 0 10 12 H 14 A 2 2 0 0 1 14 16 H 9 M 12 6 V 18",
            ["SelectAll"] = "M 16 3 H 6 Q 3 3 3 6 V 16 M 7 18 V 10 Q 7 7 10 7 H 18 Q 21 7 21 10 V 18 Q 21 21 18 21 H 10 Q 7 21 7 18 Z M 11 14 L 13 16 L 17 12",
            ["ClearSelection"] = "M 16 3 H 6 Q 3 3 3 6 V 16 M 7 18 V 10 Q 7 7 10 7 H 18 Q 21 7 21 10 V 18 Q 21 21 18 21 H 10 Q 7 21 7 18 Z M 11 14 H 17",
            ["NewChat"] = "M 4 4 H 20 Q 21 4 21 5 V 16 Q 21 17 20 17 H 11 L 3 21 V 5 Q 3 4 4 4 Z M 12 7.5 V 13.5 M 9 10.5 H 15",
            ["Check"] = "M 4 12 L 9 17 L 20 6",
            ["ArrowRight"] = "M 4 12 H 20 M 13 5 L 20 12 L 13 19",
            ["ArrowLeft"] = "M 20 12 H 4 M 11 5 L 4 12 L 11 19",
            ["ArrowUp"] = "M 12 19 V 5 M 5 12 L 12 5 L 19 12",
            ["ArrowDown"] = "M 12 5 V 19 M 19 12 L 12 19 L 5 12",
            ["AtSign"] = "M 16 12 A 4 4 0 1 1 8 12 A 4 4 0 1 1 16 12 M 16 8 V 14 A 2.8 2.8 0 0 0 21.6 14 V 12 A 9.5 9.5 0 1 0 17.1 20.1",
            ["Reply"] = "M 10 5 L 3 11 L 10 17 M 4 11 H 12 C 17 11 20.5 13.4 21 19",
            ["ChevronDown"] = "M 6 9 L 12 15 L 18 9",
            ["ChevronUp"] = "M 6 15 L 12 9 L 18 15",
            ["Wrench"] = "M 14.7 6.3 A 1 1 0 0 0 14.7 7.7 L 16.3 9.3 A 1 1 0 0 0 17.7 9.3 L 21.47 5.53 A 6 6 0 0 1 13.53 13.47 L 6.62 20.38 A 2.12 2.12 0 0 1 3.62 17.38 L 10.53 10.47 A 6 6 0 0 1 18.47 2.53 L 14.71 6.29 Z",
            ["Plug"] = "M 12 22 V 17 M 9 8 V 2 M 15 8 V 2 M 18 8 V 13 A 4 4 0 0 1 14 17 H 10 A 4 4 0 0 1 6 13 V 8 Z",
            ["Image"] = "M 5 3 H 19 A 2 2 0 0 1 21 5 V 19 A 2 2 0 0 1 19 21 H 5 A 2 2 0 0 1 3 19 V 5 A 2 2 0 0 1 5 3 Z M 11 9 A 2 2 0 1 1 7 9 A 2 2 0 1 1 11 9 M 21 15 L 17.9 11.9 A 2 2 0 0 0 15.1 11.9 L 6 21",
            ["PaperPlane"] = "M 22 2 L 15 22 L 11 13 L 2 9 Z M 22 2 L 11 13",
            ["Refresh"] = "M 20 3 V 9 H 14 M 20 9 A 8 8 0 0 0 5 6 M 4 21 V 15 H 10 M 4 15 A 8 8 0 0 0 19 18",
            ["Copy"] = "M 8 8 H 20 V 21 H 8 Z M 16 4 V 3 H 3 V 16 H 4",
            ["Edit"] = "M 15 4 L 20 9 L 9 20 L 3 21 L 4 15 Z M 13 6 L 18 11",
            ["Trash"] = "M 3 6 H 21 M 8 6 V 3 H 16 V 6 M 5 6 L 6 21 H 18 L 19 6 M 10 10 V 17 M 14 10 V 17",
            ["Emoji"] = "M 21 12 A 9 9 0 1 1 3 12 A 9 9 0 1 1 21 12 M 9 9.5 H 9.2 M 14.8 9.5 H 15 M 8 14 C 9.5 16.5 14.5 16.5 16 14",
            ["Attach"] = "M 8 13 L 15 6 C 19 2 23 7 19 11 L 10 20 C 5 25 0 19 5 14 L 14 5 M 8 13 C 5 16 8 19 11 16 L 17 10",
            ["Pause"] = "M 8 5 V 19 M 16 5 V 19",
            ["Play"] = "M 7 4 L 20 12 L 7 20 Z",
            ["Lightning"] = "M 13 2 L 4 14 H 11 L 10 22 L 20 10 H 13 Z",
            ["LightningFast"] = "M 13 2 L 4 14 H 11 L 10 22 L 20 10 H 13 Z",
            ["LightningUltrafast"] = "M 11 2 L 2 13 H 8 L 6 22 L 16 10 H 9 Z M 17 3 H 18.5 L 17.6 8 H 23 L 13.5 21 H 11.7 L 20 9.5 H 15.8 Z",
            ["Stop"] = "M 5 5 H 19 V 19 H 5 Z",
            ["Panel"] = "M 3 4 H 21 V 20 H 3 Z M 15 4 V 20",
            ["Tiles"] = "M 4 4 H 17 V 10.5 H 4 Z M 7 13.5 H 20 V 20 H 7 Z",
            ["Chat"] = "M 4 4 H 20 V 17 H 9 L 4 21 Z M 8 9 H 16 M 8 13 H 13",
            ["Link"] = "M 9 15 L 15 9 M 8 12 L 5 15 C 1 19 5 23 9 19 L 12 16 M 12 8 L 15 5 C 19 1 23 5 19 9 L 16 12",
            ["Download"] = "M 12 3 V 16 M 6 10 L 12 16 L 18 10 M 4 17 V 21 H 20 V 17",
            ["List"] = "M 9 6 H 20 M 9 12 H 20 M 9 18 H 20 M 4 6 H 4.2 M 4 12 H 4.2 M 4 18 H 4.2",
            // 会话工作面板（2026-11-03）：思考 / 命令 / 文件 / 抓取 / 取消 / 未知
            ["Sparkle"] = "M 11 3 L 12.8 9.2 L 19 11 L 12.8 12.8 L 11 19 L 9.2 12.8 L 3 11 L 9.2 9.2 Z M 18.5 16 V 21 M 16 18.5 H 21",
            ["Terminal"] = "M 3 5 H 21 V 19 H 3 Z M 7 10 L 10 12.5 L 7 15 M 12.5 15 H 17",
            ["Prompt"] = "M 4 5 L 10 11 L 4 17 M 12 19 H 20",
            ["Bot"] = "M 12 8 V 4 H 8 M 6 8 H 18 Q 20 8 20 10 V 18 Q 20 20 18 20 H 6 Q 4 20 4 18 V 10 Q 4 8 6 8 Z M 2 14 H 4 M 20 14 H 22 M 9 13 V 15 M 15 13 V 15",
            ["Layers"] = "M 3 8 L 12 3 L 21 8 L 12 13 Z M 3 12 L 12 17 L 21 12 M 3 16 L 12 21 L 21 16",
            ["File"] = "M 6 3 H 14 L 19 8 V 21 H 6 Z M 14 3 V 8 H 19 M 9 13 H 16 M 9 17 H 14",
            ["Globe"] = "M 21 12 A 9 9 0 1 1 3 12 A 9 9 0 1 1 21 12 M 3.5 9 H 20.5 M 3.5 15 H 20.5 M 12 3 C 8 7 8 17 12 21 C 16 17 16 7 12 3",
            ["Cancel"] = "M 21 12 A 9 9 0 1 1 3 12 A 9 9 0 1 1 21 12 M 5.7 5.7 L 18.3 18.3",
            ["Question"] = "M 9 9.5 A 3 3 0 1 1 13.5 12 C 12.5 12.6 12 13.2 12 14.5 M 12 18 H 12.2",
            ["Info"] = "M 21 12 A 9 9 0 1 1 3 12 A 9 9 0 1 1 21 12 M 12 11 V 16 M 12 7.8 H 12.2",
            ["Flag"] = "M 5 21 V 4 M 5 4 H 17 L 14.5 8 L 17 12 H 5",
            ["JumpToEnd"] = "M 5 5 L 12 12 L 5 19 M 18 5 V 19",
            ["ChevronRight"] = "M 9 6 L 15 12 L 9 18",
            ["ChevronLeft"] = "M 15 6 L 9 12 L 15 18",
            // 会话分支：主干与一条分出的支线（2026-11-04）
            ["Branch"] = "M 6 3 V 15.5 M 8.5 18 A 2.5 2.5 0 1 1 3.5 18 A 2.5 2.5 0 1 1 8.5 18 M 20.5 6 A 2.5 2.5 0 1 1 15.5 6 A 2.5 2.5 0 1 1 20.5 6 M 18 8.5 C 18 13 6 11.5 6 15.5",
            // 网页作品与独立预览窗（2026-11-25）
            ["Code"] = "M 8 7 L 3 12 L 8 17 M 16 7 L 21 12 L 16 17 M 14 5 L 10 19",
            ["Desktop"] = "M 3 5 H 21 V 16 H 3 Z M 9 20 H 15 M 12 16 V 20",
            ["Mobile"] = "M 7 3 H 17 V 21 H 7 Z M 11 18 H 13",
            // Decision API 群聊调度规则入口（2026-11-26）
            ["Decision"] = "M 12 3 L 19 10 L 12 17 L 5 10 Z M 12 17 V 21 M 8 21 H 16",
            // 工作区/状态异常统一警告三角图标
            ["Warning"] = "M 12 3 L 21 19 H 3 Z M 12 9.5 V 13.5 M 12 16.5 H 12.1",
            // 独立待发引用预览条图标
            ["Quote"] = "M 4.5 13.5 V 9.5 C 4.5 7.5 6 6 8.5 5.5 M 4.5 13.5 H 9.5 V 18 H 4.5 Z M 14.5 13.5 V 9.5 C 14.5 7.5 16 6 18.5 5.5 M 14.5 13.5 H 19.5 V 18 H 14.5 Z",
            // 新建会话与远程目录选择窗口图标
            ["FolderOpen"] = "M 6 14 L 7.5 11.1 A 2 2 0 0 1 9.24 10 H 20 A 2 2 0 0 1 21.94 12.5 L 20.4 18.5 A 2 2 0 0 1 18.45 20 H 4 A 2 2 0 0 1 2 18 V 5 A 2 2 0 0 1 4 3 H 7.9 A 2 2 0 0 1 9.59 3.9 L 10.4 5.1 A 2 2 0 0 0 12.07 6 H 18 A 2 2 0 0 1 20 8 V 10",
            ["Lock"] = "M 6 11 H 18 A 2 2 0 0 1 20 13 V 20 A 2 2 0 0 1 18 22 H 6 A 2 2 0 0 1 4 20 V 13 A 2 2 0 0 1 6 11 Z M 8 11 V 7 A 4 4 0 0 1 16 7 V 11",
            ["EyeOff"] = "M 9.9 4.24 A 9 9 0 0 1 12 4 C 18.5 4 22 12 22 12 A 17 17 0 0 1 19.8 15.2 M 6.6 6.6 A 17 17 0 0 0 2 12 C 2 12 5.5 20 12 20 A 9.7 9.7 0 0 0 17.4 18.4 M 2 2 L 22 22",
            ["Bookmark"] = "M 19 21 L 12 17 L 5 21 V 5 A 2 2 0 0 1 7 3 H 17 A 2 2 0 0 1 19 5 Z"
        };
        return paths.ToDictionary(pair => pair.Key, pair =>
        {
            var geometry = Geometry.Parse(pair.Value);
            geometry.Freeze();
            return geometry;
        }, StringComparer.OrdinalIgnoreCase);
    }
}
