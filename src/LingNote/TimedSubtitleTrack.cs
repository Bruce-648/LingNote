using System.Globalization;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;

namespace LingNote;

internal sealed record TimedSubtitle(double Start,double End,string Text);

internal sealed partial class TimedSubtitleTrack
{
    internal IReadOnlyList<TimedSubtitle> Cues { get; }
    private readonly double[] lastEnds;

    internal TimedSubtitleTrack(IEnumerable<TimedSubtitle> cues)
    {
        Cues=cues.Where(cue=>double.IsFinite(cue.Start)&&double.IsFinite(cue.End)&&
            cue.Start>=0&&cue.End>cue.Start&&!string.IsNullOrWhiteSpace(cue.Text))
            .OrderBy(cue=>cue.Start).ToArray();
        lastEnds=new double[Cues.Count];
        for(int index=0;index<Cues.Count;index++)
            lastEnds[index]=Math.Max(Cues[index].End,index==0?0:lastEnds[index-1]);
    }

    internal string At(double position)
    {
        int low=0,high=Cues.Count;
        while(low<high)
        {
            int middle=low+(high-low)/2;
            if(Cues[middle].Start<=position) low=middle+1;
            else high=middle;
        }
        if(low==0||lastEnds[low-1]<=position) return "";
        if(low==1||lastEnds[low-2]<=position) return Cues[low-1].Text;
        var active=new List<string>();
        for(int index=low-1;index>=0&&lastEnds[index]>position;index--)
            if(Cues[index].End>position) active.Add(Cues[index].Text);
        active.Reverse();
        return string.Join("\n",active);
    }

    internal static TimedSubtitleTrack Parse(string content)
    {
        var cues=new List<TimedSubtitle>();
        foreach(string block in BlankLine().Split(content.TrimStart('\uFEFF').Replace("\r\n","\n").Replace('\r','\n')))
        {
            string[] lines=block.Split('\n');
            if(lines[0].StartsWith("NOTE",StringComparison.Ordinal)||
                lines[0].Trim() is "STYLE" or "REGION") continue;
            int timeLine=Array.FindIndex(lines,line=>CueTime().IsMatch(line));
            if(timeLine<0) continue;
            var time=CueTime().Match(lines[timeLine]);
            string text=WebUtility.HtmlDecode(Markup().Replace(string.Join("\n",lines.Skip(timeLine+1)),"")).Trim();
            cues.Add(new TimedSubtitle(Seconds(time.Groups["start"].Value),Seconds(time.Groups["end"].Value),text));
        }
        var track=new TimedSubtitleTrack(cues);
        if(track.Cues.Count==0) throw new InvalidDataException("这个字幕文件没有可用的时间戳。请选择 SRT 或 WebVTT 字幕。");
        return track;
    }

    private static double Seconds(string timestamp)
    {
        string[] fields=timestamp.Split(':');
        return double.Parse(fields[^1].Replace(',','.'),CultureInfo.InvariantCulture)+
            60*int.Parse(fields[^2],CultureInfo.InvariantCulture)+
            (fields.Length==3?3600d*int.Parse(fields[0],CultureInfo.InvariantCulture):0);
    }

    [GeneratedRegex(@"^\s*(?<start>(?:\d{1,9}:)?\d{2}:\d{2}[.,]\d{3})\s+-->\s+(?<end>(?:\d{1,9}:)?\d{2}:\d{2}[.,]\d{3})(?:\s|$)")]
    private static partial Regex CueTime();
    [GeneratedRegex(@"\n[ \t]*\n")]
    private static partial Regex BlankLine();
    [GeneratedRegex("<[^>]*>")]
    private static partial Regex Markup();
}
