using System.Text.RegularExpressions;

namespace LingNote;

/// <summary>Keeps unfinished speech mutable until a second pass agrees or a pause closes it.</summary>
internal sealed partial class CaptionAgreement(string language,bool translateToEnglish)
{
    private const double TimestampTolerance=0.85;
    private IReadOnlyList<CaptionSegment> previous=[];
    private CaptionSegment? lastConfirmed;
    private CaptionSegment? precedingConfirmed;
    internal double ConfirmedEnd=>lastConfirmed?.End??0;

    internal string PromptFor(double fromSeconds)
    {
        var context=lastConfirmed is { } last&&last.End<fromSeconds-0.15?last:precedingConfirmed;
        if(context is null||context.End>=fromSeconds-0.15) return "";
        return context.Text.Length>140?context.Text[^140..]:context.Text;
    }

    internal CaptionUpdate Apply(IReadOnlyList<CaptionSegment> decoded,double windowStart,double windowEnd,
        bool speechEnded,bool atCapacity,bool delayed)
    {
        var candidates=new List<CaptionSegment>();
        foreach(var decodedSegment in decoded)
        {
            bool chinese=!translateToEnglish&&(language=="zh"||language=="auto"&&decodedSegment.Language=="zh");
            string text=RemoveRepetition(chinese?ChineseCaptionText.Simplify(decodedSegment.Text):decodedSegment.Text);
            if(text.Length==0) continue;
            var segment=decodedSegment with
            {
                Start=windowStart+Math.Clamp(decodedSegment.Start,0,windowEnd-windowStart),
                End=windowStart+Math.Clamp(decodedSegment.End,0,windowEnd-windowStart),
                Text=text
            };
            if(lastConfirmed is { } finalSegment)
            {
                if(segment.End<=finalSegment.End+0.12) continue;
                if(segment.Start<finalSegment.End+0.25)
                {
                    text=RemoveOverlap(finalSegment.Text,text);
                    if(text.Length==0) continue;
                    segment=segment with {Start=Math.Max(segment.Start,finalSegment.End),Text=text};
                }
            }
            candidates.Add(segment);
        }

        var final=new List<CaptionLine>();
        if(candidates.Count==0&&speechEnded&&previous.Count>0)
            candidates.AddRange(previous);

        int confirmed=0;
        foreach(var candidate in candidates)
        {
            bool agrees=confirmed<previous.Count&&Agree(previous[confirmed],candidate);
            bool closesSentence=windowEnd-candidate.End>=0.67;
            // At capacity, a confirmed segment boundary preserves the overlap even during long speech.
            // If the model emits just one long segment, use its end and keep the remaining audio.
            if(!(speechEnded||agrees&&closesSentence||atCapacity&&(closesSentence||confirmed==0))) break;
            precedingConfirmed=lastConfirmed;
            lastConfirmed=candidate;
            final.Add(new CaptionLine(candidate.Start,candidate.Text));
            confirmed++;
        }

        if(candidates.Count>0||speechEnded)
            previous=candidates.Skip(confirmed).ToArray();
        CaptionLine? draft=previous.Count==0?null:new CaptionLine(previous[0].Start,string.Join(" ",previous.Select(segment=>segment.Text)));
        return new CaptionUpdate(final,draft,speechEnded,delayed);
    }

    private static bool Agree(CaptionSegment a,CaptionSegment b)=>
        Math.Abs(a.Start-b.Start)<TimestampTolerance&&Math.Abs(a.End-b.End)<TimestampTolerance&&
        Keys(a.Text).SequenceEqual(Keys(b.Text),StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<string> Keys(string text)=>Tokens().Matches(text).Select(token=>token.Value);

    private static string RemoveOverlap(string confirmed,string candidate)
    {
        string[] tail=Keys(confirmed).TakeLast(24).ToArray();
        var head=Tokens().Matches(candidate);
        for(int count=Math.Min(tail.Length,head.Count);count>=1;count--)
        {
            if(count==1&&head[0].Length<3) continue;
            if(tail.TakeLast(count).SequenceEqual(head.Take(count).Select(token=>token.Value),StringComparer.OrdinalIgnoreCase))
            {
                var end=head[count-1].Index+head[count-1].Length;
                return candidate[end..].TrimStart(' ','.',',','，','。','、','!','！','?','？',';','；');
            }
        }
        return candidate;
    }

    private static string RemoveRepetition(string text)
    {
        var words=Tokens().Matches(text);
        for(int start=0;start<words.Count;start++)
        for(int length=1;length<=10&&start+length*5<=words.Count;length++)
        {
            bool repeats=true;
            for(int i=length;i<length*5&&repeats;i++)
                repeats=string.Equals(words[start+i].Value,words[start+i%length].Value,StringComparison.OrdinalIgnoreCase);
            if(repeats)
            {
                if(start<2) return "";
                return text[..words[start].Index].TrimEnd();
            }
        }
        return text;
    }

    [GeneratedRegex(@"[\u3040-\u30ff\u3400-\u9fff\uac00-\ud7a3]|[\p{L}\p{N}]+",RegexOptions.CultureInvariant)]
    private static partial Regex Tokens();
}
