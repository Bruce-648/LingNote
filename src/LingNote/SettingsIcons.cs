using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace LingNote;

/// <summary>
/// Crisp 24x24 Lucide-inspired vector icons (zero PNG pixel processing for instant Settings open)
/// plus a reusable circular "?" hover-help badge matching the app's clean rounded style.
/// </summary>
public static class SettingsIcons
{
    private static readonly SolidColorBrush DefaultStroke=FreezeBrush(Color.FromRgb(71,84,103));
    private static readonly SolidColorBrush MutedStroke=FreezeBrush(Color.FromRgb(142,152,168));
    private static readonly Dictionary<(string Name,Brush Brush),DrawingImage> Cache=new();

    // Clean 24x24 stroke-based vector paths (1.75px rounded caps/joins)
    private static readonly Dictionary<string,string> PathsByName=new(StringComparer.OrdinalIgnoreCase)
    {
        // 常规: clean slider-toggles / preferences icon
        ["settings"]="M4,6 H9 M13,6 H20 M11,4 A2,2 0 1 0 11,8 A2,2 0 1 0 11,4 Z M4,12 H15 M19,12 H20 M17,10 A2,2 0 1 0 17,14 A2,2 0 1 0 17,10 Z M4,18 H7 M11,18 H20 M9,16 A2,2 0 1 0 9,20 A2,2 0 1 0 9,16 Z",
        // AI 连接: modern sparkle / neural connection
        ["link"]="M12,3 L14.1,8.9 L20,11 L14.1,13.1 L12,19 L9.9,13.1 L4,11 L9.9,8.9 Z M18.5,3.5 L19.2,5.3 L21,6 L19.2,6.7 L18.5,8.5 L17.8,6.7 L16,6 L17.8,5.3 Z",
        // 语音与字幕: refined minimal microphone + sound arc
        ["mic"]="M12,3 A3,3 0 0 0 9,6 V11 A3,3 0 0 0 15,11 V6 A3,3 0 0 0 12,3 Z M6,10.5 A6,6 0 0 0 18,10.5 M12,16.5 V20.5 M9,20.5 H15",
        // 存储与数据: clean folder / local storage
        ["database"]="M3.5,6.5 A2,2 0 0 1 5.5,4.5 H9.4 L11.3,6.8 H18.5 A2,2 0 0 1 20.5,8.8 V17.5 A2,2 0 0 1 18.5,19.5 H5.5 A2,2 0 0 1 3.5,17.5 Z M3.5,10 H20.5",
        // 快捷键: minimal command / keyboard key
        ["keyboard"]="M3.5,6.5 A2,2 0 0 1 5.5,4.5 H18.5 A2,2 0 0 1 20.5,6.5 V17.5 A2,2 0 0 1 18.5,19.5 H5.5 A2,2 0 0 1 3.5,17.5 Z M7.5,9.5 H8.5 M11.5,9.5 H12.5 M15.5,9.5 H16.5 M7.5,13 H8.5 M11.5,13 H12.5 M15.5,13 H16.5 M8,16 H16",
        // 外观: clean palette / color brush
        ["palette"]="M12,3.5 A8.5,8.5 0 1 0 12,20.5 H13.2 A2.3,2.3 0 0 0 15.5,18.2 C15.5,17.6 15.3,17.1 14.9,16.7 C14.5,16.3 14.3,15.8 14.3,15.2 A1.8,1.8 0 0 1 16.1,13.4 H18 A2.5,2.5 0 0 0 20.5,10.9 C20.5,6.8 16.7,3.5 12,3.5 Z M8,10.5 A0.8,0.8 0 1 0 8,10.51 M11.5,7.5 A0.8,0.8 0 1 0 11.5,7.51 M15.5,9.2 A0.8,0.8 0 1 0 15.5,9.21 M7.8,14.5 A0.8,0.8 0 1 0 7.8,14.51",
        // 关于与更新: crisp circle info
        ["info"]="M12,3.5 A8.5,8.5 0 1 0 12,20.5 A8.5,8.5 0 1 0 12,3.5 Z M12,11 V16 M12,8 V8.2",
        // 高级选项
        ["sliders"]="M4,7 H20 M4,17 H20 M9,4.5 V9.5 M15,14.5 V19.5",
        // 更新刷新
        ["restore"]="M20,12 A8,8 0 1 1 17.5,6.2 M20,4 V8.5 H15.5",
        // 返回
        ["back"]="M19,12 H5 M11,6 L5,12 L11,18",
        // 搜索
        ["search"]="M11,4.5 A6.5,6.5 0 1 0 11,17.5 A6.5,6.5 0 1 0 11,4.5 Z M16,16 L20,20",
        // 密码可见
        ["eye"]="M2.5,12 C4.5,7.8 8,5.8 12,5.8 C16,5.8 19.5,7.8 21.5,12 C19.5,16.2 16,18.2 12,18.2 C8,18.2 4.5,16.2 2.5,12 Z M12,9.2 A2.8,2.8 0 1 0 12,14.8 A2.8,2.8 0 1 0 12,9.2 Z",
        // 模型芯片
        ["cpu"]="M7,7 H17 V17 H7 Z M10,10 H14 V14 H10 Z M9,3.5 V7 M15,3.5 V7 M9,17 V20.5 M15,17 V20.5 M3.5,9 H7 M3.5,15 H7 M17,9 H20.5 M17,15 H20.5",
        // 随手记: minimal notepad with pen
        ["note"]="M6,4 H14 L18,8 V19 A1.5,1.5 0 0 1 16.5,20.5 H6 A1.5,1.5 0 0 1 4.5,19 V5.5 A1.5,1.5 0 0 1 6,4 Z M13.5,4 V8.5 H18 M8,12 H14.5 M8,15.5 H12.5",
        // 问录音: modern AI chat bubble with sparkle
        ["chat"]="M4.5,6.5 A2.5,2.5 0 0 1 7,4 H17 A2.5,2.5 0 0 1 19.5,6.5 V14 A2.5,2.5 0 0 1 17,16.5 H10.5 L6.5,20 V16.5 H7 A2.5,2.5 0 0 1 4.5,14 Z M12,7.5 L12.8,9.7 L15,10.5 L12.8,11.3 L12,13.5 L11.2,11.3 L9,10.5 L11.2,9.7 Z",
        // 思维导图: central node branching to child nodes
        ["mindmap"]="M4,12 A2,2 0 1 0 8,12 A2,2 0 1 0 4,12 Z M16,6 A1.8,1.8 0 1 0 19.6,6 A1.8,1.8 0 1 0 16,6 Z M16,12 A1.8,1.8 0 1 0 19.6,12 A1.8,1.8 0 1 0 16,12 Z M16,18 A1.8,1.8 0 1 0 19.6,18 A1.8,1.8 0 1 0 16,18 Z M8,12 C11.5,12 12,6 16,6 M8,12 H16 M8,12 C11.5,12 12,18 16,18"
    };

    private static SolidColorBrush FreezeBrush(Color color)
    {
        var brush=new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static DrawingImage CreateIcon(string name,Brush brush)
    {
        if(Cache.TryGetValue((name,brush),out var cached)) return cached;
        string data=PathsByName.TryGetValue(name,out var d)?d:PathsByName["info"];
        var pen=new Pen(brush,1.75)
        {
            StartLineCap=PenLineCap.Round,
            EndLineCap=PenLineCap.Round,
            LineJoin=PenLineJoin.Round
        };
        pen.Freeze();
        var group=new DrawingGroup();
        // Invisible 24x24 bounds rect keeps optical alignment identical across every icon
        group.Children.Add(new GeometryDrawing(Brushes.Transparent,null,new RectangleGeometry(new Rect(0,0,24,24))));
        group.Children.Add(new GeometryDrawing(null,pen,Geometry.Parse(data)));
        group.Freeze();
        var img=new DrawingImage(group);
        img.Freeze();
        Cache[(name,brush)]=img;
        return img;
    }

    public static Image Image(string name,int size=18,bool white=false,Brush? tint=null)
    {
        Brush brush=tint??(white?Brushes.White:DefaultStroke);
        return new Image
        {
            Source=CreateIcon(name,brush),
            Width=size,
            Height=size,
            VerticalAlignment=VerticalAlignment.Center
        };
    }

    public static object Label(string name,string text)
    {
        var panel=new StackPanel {Orientation=Orientation.Horizontal};
        panel.Children.Add(Image(name,18));
        panel.Children.Add(new TextBlock {Text=text,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(9,0,0,0)});
        return panel;
    }

    /// <summary>
    /// Compact circular "?" icon that reveals helper text in a clean rounded tooltip on hover.
    /// </summary>
    public static FrameworkElement HelpBadge(string tooltip,bool superscript=false)
    {
        double size=superscript?13.5:15;
        var circle=new Ellipse
        {
            Width=size,
            Height=size,
            Stroke=MutedStroke,
            StrokeThickness=1.25,
            Fill=Brushes.Transparent
        };
        var mark=new TextBlock
        {
            Text="?",
            FontSize=superscript?9.2:10,
            FontWeight=FontWeights.SemiBold,
            Foreground=MutedStroke,
            HorizontalAlignment=HorizontalAlignment.Center,
            VerticalAlignment=VerticalAlignment.Center,
            Margin=new Thickness(0,-0.4,0,0)
        };
        var grid=new Grid
        {
            Width=size,
            Height=size,
            Background=Brushes.Transparent,
            Cursor=Cursors.Help,
            VerticalAlignment=superscript?VerticalAlignment.Top:VerticalAlignment.Center,
            Margin=superscript?new Thickness(2,-2,0,0):new Thickness(7,0,0,0),
            ToolTip=tooltip
        };
        grid.Children.Add(circle);
        grid.Children.Add(mark);
        ToolTipService.SetInitialShowDelay(grid,120);
        ToolTipService.SetBetweenShowDelay(grid,100);
        ToolTipService.SetShowDuration(grid,16000);
        grid.MouseEnter+=(_,_)=>
        {
            Brush hover=Application.Current?.TryFindResource("Accent") as Brush??DefaultStroke;
            circle.Stroke=hover;
            mark.Foreground=hover;
        };
        grid.MouseLeave+=(_,_)=>
        {
            circle.Stroke=MutedStroke;
            mark.Foreground=MutedStroke;
        };
        return grid;
    }
}
