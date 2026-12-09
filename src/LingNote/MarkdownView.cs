using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows;
using System.Text;
using System.Text.RegularExpressions;

namespace LingNote;
public static class MarkdownView
{
    private static readonly MarkdownPipeline Pipeline=new MarkdownPipelineBuilder().UsePipeTables().Build();
    private static readonly Regex TimestampPattern=new(@"\[((?:\d{1,2}:)?\d{1,2}:\d{2})\]",RegexOptions.Compiled);

    public static FlowDocument Render(string markdown)=>Render(markdown,null,null);

    internal static FlowDocument Render(string markdown,Action<double>? onTimestampClick,Action? onTodoToggled=null)
    {
        var result=new FlowDocument
        {
            FontFamily=(FontFamily)Application.Current.FindResource("AppFont"),
            FontSize=15,
            PagePadding=new Thickness(8),
            LineHeight=25,
            Foreground=new SolidColorBrush(Color.FromRgb(35,46,63))
        };
        foreach(var block in Markdown.Parse(ReadableMath(markdown),Pipeline))
            Add(result.Blocks,block,onTimestampClick,onTodoToggled);
        return result;
    }

    private static void Add(BlockCollection target,Markdig.Syntax.Block block,Action<double>? onTimestampClick,Action? onTodoToggled)
    {
        if(block is Markdig.Extensions.Tables.Table table) {
            var view=new System.Windows.Documents.Table {CellSpacing=0,Margin=new Thickness(0,8,0,16)};
            var rows=new TableRowGroup();view.RowGroups.Add(rows);
            foreach(var row in table.OfType<Markdig.Extensions.Tables.TableRow>()) {
                var rendered=new System.Windows.Documents.TableRow();rows.Rows.Add(rendered);
                foreach(var cell in row.OfType<Markdig.Extensions.Tables.TableCell>()) {
                    var renderedCell=new System.Windows.Documents.TableCell {Padding=new Thickness(9,6,9,6),BorderBrush=(Brush)Application.Current.FindResource("Line"),BorderThickness=new Thickness(.5),ColumnSpan=Math.Max(1,cell.ColumnSpan)};
                    foreach(var child in cell) Add(renderedCell.Blocks,child,onTimestampClick,onTodoToggled);
                    foreach(var paragraph in renderedCell.Blocks.OfType<Paragraph>()) paragraph.Margin=new Thickness(0);
                    if(row.IsHeader){renderedCell.FontWeight=FontWeights.SemiBold;renderedCell.Background=new SolidColorBrush(Color.FromRgb(245,247,251));}
                    rendered.Cells.Add(renderedCell);
                }
            }
            target.Add(view);
        }
        else if(block is ListBlock list) {
            var view=new System.Windows.Documents.List
            {
                MarkerStyle=list.IsOrdered?TextMarkerStyle.Decimal:TextMarkerStyle.Disc,
                StartIndex=list.IsOrdered&&int.TryParse(list.OrderedStart,out var start)?Math.Max(1,start):1,
                Margin=new Thickness(0,4,0,12)
            };
            bool allTodos=true;
            int itemCount=0;
            foreach(var item in list.OfType<ListItemBlock>()) {
                itemCount++;
                var li=new ListItem();
                foreach(var child in item) Add(li.Blocks,child,onTimestampClick,onTodoToggled);
                foreach(var paragraph in li.Blocks.OfType<Paragraph>()) paragraph.Margin=new Thickness(0,2,0,4);
                bool hasTodo=TryConvertToTodoItem(li,onTodoToggled);
                if(!hasTodo) allTodos=false;
                view.ListItems.Add(li);
            }
            if(allTodos&&itemCount>0) { view.MarkerStyle=TextMarkerStyle.None; view.Padding=new Thickness(4,0,0,0); }
            target.Add(view);
        }
        else if(block is FencedCodeBlock code) {
            target.Add(new Paragraph(new Run(code.Lines.ToString())) { Tag="code:"+code.Info,FontFamily=(FontFamily)Application.Current.FindResource("AppFont"),FontSize=15,Background=new SolidColorBrush(Color.FromRgb(245,247,251)),Padding=new Thickness(14),Margin=new Thickness(0,8,0,14) });
        }
        else if(block is ThematicBreakBlock)
            target.Add(new Paragraph(new Run("────────────────────────")) { Tag="rule",Foreground=Brushes.LightGray });
        else if(block is LeafBlock leaf) {
            var p=new Paragraph {Margin=new Thickness(0,6,0,12)};
            if(leaf.Inline!=null) Inlines(p.Inlines,leaf.Inline,onTimestampClick);
            else AddTextWithTimestamps(p.Inlines,leaf.Lines.ToString(),onTimestampClick);
            if(block is HeadingBlock heading) {
                p.Tag="heading:"+heading.Level;
                p.FontSize=heading.Level switch {1=>23,2=>19,3=>16.5,_=>15};
                p.FontWeight=FontWeights.SemiBold;
                p.Margin=new Thickness(0,18,0,10);
            }
            else
            {
                TryStyleSpeakerPrefix(p);
            }
            target.Add(p);
        }
        else if(block is ContainerBlock container) {
            var section=new Section {Tag=block is QuoteBlock?"quote":null};
            foreach(var child in container) Add(section.Blocks,child,onTimestampClick,onTodoToggled);
            if(block is QuoteBlock){
                section.Background=(Brush)Application.Current.FindResource("Supplement");
                section.BorderBrush=(Brush)Application.Current.FindResource("Accent");
                section.BorderThickness=new Thickness(5,0,0,0);
                section.Padding=new Thickness(18,8,14,8);
                section.Margin=new Thickness(0,8,0,14);
                if(section.Blocks.FirstBlock is Paragraph title&&new TextRange(title.ContentStart,title.ContentEnd).Text.TrimStart().StartsWith("补充")){
                    title.Foreground=(Brush)Application.Current.FindResource("Accent");
                    title.FontWeight=FontWeights.SemiBold;
                }
            }
            target.Add(section);
        }
    }

    private static readonly Regex SpeakerPrefixPattern=new(@"^(?:(\[(?:我方|对方|发言人[^\]]{0,8}|Speaker\s*[A-Z0-9])\])\s*|((?:主持人|主讲人|讲者|受访者|提问者|发言人\s*[A-Z0-9]|Speaker\s*[A-Z0-9])[：:])\s*)",RegexOptions.Compiled);

    private static void TryStyleSpeakerPrefix(Paragraph p)
    {
        if(p.Inlines.FirstInline is not Run firstRun) return;
        var m=SpeakerPrefixPattern.Match(firstRun.Text);
        if(!m.Success) return;
        string raw=m.Value.Trim();
        string label=raw.Trim('[',']','：',':');
        firstRun.Text=firstRun.Text[m.Length..];
        bool isSelf=label is "我方" or "提问者";
        var badge=new Border
        {
            Background=new SolidColorBrush(isSelf?Color.FromRgb(236,253,245):Color.FromRgb(243,244,246)),
            BorderBrush=new SolidColorBrush(isSelf?Color.FromRgb(167,243,208):Color.FromRgb(209,213,219)),
            BorderThickness=new Thickness(1),
            CornerRadius=new CornerRadius(5),
            Padding=new Thickness(6,1,6,1),
            Margin=new Thickness(0,0,7,-2),
            Child=new TextBlock
            {
                Text=label,
                FontSize=11.5,
                FontWeight=FontWeights.SemiBold,
                Foreground=new SolidColorBrush(isSelf?Color.FromRgb(5,150,105):Color.FromRgb(55,65,81))
            }
        };
        p.Inlines.InsertBefore(firstRun,new InlineUIContainer(badge) { BaselineAlignment=BaselineAlignment.Center, Tag="spk:"+raw });
    }

    private static bool TryConvertToTodoItem(ListItem li,Action? onTodoToggled)
    {
        if(li.Blocks.FirstBlock is not Paragraph p || p.Inlines.FirstInline is not Run firstRun) return false;
        string text=firstRun.Text;
        bool isUnchecked=text.StartsWith("[ ] ",StringComparison.Ordinal);
        bool isChecked=text.StartsWith("[x] ",StringComparison.OrdinalIgnoreCase);
        if(!isUnchecked&&!isChecked) return false;

        firstRun.Text=text[4..];
        var box=new CheckBox
        {
            IsChecked=isChecked,
            VerticalAlignment=VerticalAlignment.Center,
            Margin=new Thickness(0,0,7,-2),
            Cursor=Cursors.Hand
        };
        var container=new InlineUIContainer(box) { BaselineAlignment=BaselineAlignment.Center, Tag=isChecked?"todo:1":"todo:0" };
        void ApplyVisual(bool done)
        {
            container.Tag=done?"todo:1":"todo:0";
            p.Foreground=done?new SolidColorBrush(Color.FromRgb(148,163,184)):new SolidColorBrush(Color.FromRgb(35,46,63));
        }
        ApplyVisual(isChecked);
        box.Checked+=(_,_)=>{ ApplyVisual(true); onTodoToggled?.Invoke(); };
        box.Unchecked+=(_,_)=>{ ApplyVisual(false); onTodoToggled?.Invoke(); };
        p.Inlines.InsertBefore(firstRun,container);
        return true;
    }

    private static void Inlines(InlineCollection target,ContainerInline container,Action<double>? onTimestampClick)
    {
        foreach(var inline in container) {
            switch(inline) {
                case LiteralInline text:
                    AddTextWithTimestamps(target,text.Content.ToString(),onTimestampClick);
                    break;
                case CodeInline code:
                    if(onTimestampClick!=null&&TryMatchWholeTimestamp(code.Content,out string label,out double seconds))
                        target.Add(CreateTimestampBadge(label,seconds,onTimestampClick));
                    else
                        target.Add(new Run(code.Content) {Tag="code",FontFamily=(FontFamily)Application.Current.FindResource("AppFont"),Background=new SolidColorBrush(Color.FromRgb(240,244,250))});
                    break;
                case LineBreakInline:
                    target.Add(new LineBreak());
                    break;
                case EmphasisInline emphasis:
                    var span=new Span();
                    if(emphasis.DelimiterCount>=2) span.FontWeight=FontWeights.Bold;
                    else span.FontStyle=FontStyles.Italic;
                    Inlines(span.Inlines,emphasis,onTimestampClick);
                    target.Add(span);
                    break;
                case LinkInline link:
                    var textSpan=new Span {Tag="link:"+link.Url,Foreground=new SolidColorBrush(Color.FromRgb(37,99,235))};
                    Inlines(textSpan.Inlines,link,onTimestampClick);
                    target.Add(textSpan);
                    break;
                case ContainerInline nested:
                    Inlines(target,nested,onTimestampClick);
                    break;
            }
        }
    }

    private static bool TryMatchWholeTimestamp(string text,out string label,out double seconds)
    {
        label=""; seconds=0;
        var m=TimestampPattern.Match(text.Trim());
        if(!m.Success||m.Length!=text.Trim().Length) return false;
        label=m.Groups[1].Value;
        return SceneTemplates.TryParseTimestamp(label,out seconds);
    }

    private static void AddTextWithTimestamps(InlineCollection target,string raw,Action<double>? onTimestampClick)
    {
        if(onTimestampClick==null||!raw.Contains('['))
        {
            target.Add(new Run(raw));
            return;
        }
        int cursor=0;
        foreach(Match m in TimestampPattern.Matches(raw))
        {
            string label=m.Groups[1].Value;
            if(!SceneTemplates.TryParseTimestamp(label,out double seconds)) continue;
            if(m.Index>cursor) target.Add(new Run(raw[cursor..m.Index]));
            target.Add(CreateTimestampBadge(label,seconds,onTimestampClick));
            cursor=m.Index+m.Length;
        }
        if(cursor<raw.Length) target.Add(new Run(raw[cursor..]));
    }

    private static InlineUIContainer CreateTimestampBadge(string label,double seconds,Action<double> onClick)
    {
        Brush accent=Application.Current?.TryFindResource("Accent") as Brush??new SolidColorBrush(Color.FromRgb(18,99,241));
        var pill=new Border
        {
            Background=new SolidColorBrush(Color.FromRgb(239,246,255)),
            BorderBrush=new SolidColorBrush(Color.FromRgb(191,219,254)),
            BorderThickness=new Thickness(1),
            CornerRadius=new CornerRadius(6),
            Padding=new Thickness(6,1,6,1),
            Margin=new Thickness(3,0,3,-2),
            Cursor=Cursors.Hand,
            ToolTip=$"点击定位至 {label} 试听原声并核对原话",
            Child=new TextBlock
            {
                Text="▶ "+label,
                FontSize=11.5,
                FontWeight=FontWeights.Medium,
                Foreground=accent,
                VerticalAlignment=VerticalAlignment.Center
            }
        };
        pill.MouseEnter+=(_,_)=>pill.Background=new SolidColorBrush(Color.FromRgb(219,234,254));
        pill.MouseLeave+=(_,_)=>pill.Background=new SolidColorBrush(Color.FromRgb(239,246,255));
        pill.MouseLeftButtonUp+=(_,e)=>{ e.Handled=true; onClick(seconds); };
        return new InlineUIContainer(pill) { BaselineAlignment=BaselineAlignment.Center, Tag="ts:"+label };
    }

    // Keep existing notes readable without sending their contents back to AI.
    // Code spans and fenced code are intentionally left verbatim.
    public static string ReadableMath(string text)
    {
        return Regex.Replace(text,@"(```[\s\S]*?```|`[^`\n]*`)|\\\(([\s\S]*?)\\\)|\\\[([\s\S]*?)\\\]|\$\$([\s\S]*?)\$\$|(?<!\$)\$([^$\n]+)\$(?!\$)",m=> {
            if(m.Groups[1].Success)return m.Value;
            var math=m.Groups.Cast<Group>().Skip(2).First(g=>g.Success).Value;
            math=Regex.Replace(math,@"\\(?:text|mathrm|mathbf|operatorname)\s*\{([^{}]*)\}","$1");
            foreach(var (command,symbol) in new[]{("times","×"),("cdot","·"),("leq","≤"),("geq","≥"),("neq","≠"),("approx","≈"),("alpha","α"),("beta","β"),("Delta","Δ"),("pi","π")})
                math=Regex.Replace(math,@"\\"+command+@"(?![A-Za-z])",symbol);
            math=Regex.Replace(math,@"\\frac\{([^{}]+)\}\{([^{}]+)\}","($1)/($2)");
            math=Regex.Replace(math,@"\^\{([^{}]+)\}|\^([0-9]+)",p=> {
                var exponent=p.Groups[1].Success?p.Groups[1].Value:p.Groups[2].Value;
                const string normal="0123456789+-=()ni",superscript="⁰¹²³⁴⁵⁶⁷⁸⁹⁺⁻⁼⁽⁾ⁿⁱ";
                return exponent.All(c=>normal.Contains(c))?string.Concat(exponent.Select(c=>superscript[normal.IndexOf(c)])):"^("+exponent+")";
            });
            return math.Replace(@"\,"," ").Replace(@"\;"," ").Replace(@"\%","%").Replace(@"\left","").Replace(@"\right","").Trim();
        });
    }

    public static string ToMarkdown(FlowDocument document)=>WriteBlocks(document.Blocks).TrimEnd();
    private static string WriteBlocks(BlockCollection blocks)
    {
        var text=new StringBuilder();
        foreach(var block in blocks) {
            switch(block) {
                case Paragraph p:
                    var tag=p.Tag as string??"";
                    if(tag=="rule"){text.Append("---\n\n");break;}
                    if(tag.StartsWith("code:")){text.Append("```"+tag[5..]+"\n"+new TextRange(p.ContentStart,p.ContentEnd).Text.TrimEnd('\r','\n')+"\n```\n\n");break;}
                    if(tag.StartsWith("heading:"))text.Append(new string('#',int.Parse(tag[8..]))+" ");
                    text.Append(WriteInlines(p.Inlines)).Append("\n\n");break;
                case System.Windows.Documents.List list:
                    int index=list.StartIndex;
                    foreach(var item in list.ListItems){var body=WriteBlocks(item.Blocks).TrimEnd();var marker=list.MarkerStyle==TextMarkerStyle.Decimal?$"{index++}. ":"- ";var lines=body.Split('\n');text.Append(marker).Append(lines[0]).Append('\n');foreach(var line in lines.Skip(1))text.Append(new string(' ',marker.Length)).Append(line).Append('\n');}
                    text.Append('\n');break;
                case System.Windows.Documents.Table table:
                    bool header=true;
                    foreach(var group in table.RowGroups)foreach(var row in group.Rows){text.Append("| ").Append(string.Join(" | ",row.Cells.Select(c=>WriteBlocks(c.Blocks).Trim().Replace("\n"," ").Replace("|",@"\|")))).Append(" |\n");if(header){text.Append("| ").Append(string.Join(" | ",row.Cells.Select(_=>"---"))).Append(" |\n");header=false;}}
                    text.Append('\n');break;
                case Section section:
                    var content=WriteBlocks(section.Blocks);
                    text.Append(section.Tag as string=="quote"?string.Join("\n",content.TrimEnd().Split('\n').Select(line=>"> "+line))+"\n\n":content);break;
            }
        }
        return text.ToString();
    }
    private static string WriteInlines(InlineCollection inlines)
    {
        var text=new StringBuilder();
        foreach(var inline in inlines) {
            var tag=inline.Tag as string??"";
            if(tag.StartsWith("ts:")) { text.Append('[').Append(tag[3..]).Append(']'); continue; }
            if(tag.StartsWith("spk:")) { text.Append(tag[4..]).Append(' '); continue; }
            if(tag=="todo:1") { text.Append("[x] "); continue; }
            if(tag=="todo:0") { text.Append("[ ] "); continue; }

            var value=inline switch {Run run=>run.Text,Span span=>WriteInlines(span.Inlines),LineBreak=>"  \n",_=>""};
            if(tag=="code") value="`"+value+"`";
            else if(inline is Run) value=Regex.Replace(value,@"([\\`*\[\]<>_])",@"\$1");
            if(tag.StartsWith("link:")) value="["+value+"]("+tag[5..]+")";
            if(inline.ReadLocalValue(TextElement.FontWeightProperty)!=DependencyProperty.UnsetValue&&inline.FontWeight==FontWeights.Bold) value="**"+value+"**";
            if(inline.ReadLocalValue(TextElement.FontStyleProperty)!=DependencyProperty.UnsetValue&&inline.FontStyle==FontStyles.Italic) value="*"+value+"*";
            text.Append(value);
        }
        return text.ToString();
    }
}
