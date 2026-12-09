using System.Globalization;

namespace LingNote;

internal sealed record RecognitionLanguage(string Code,string Label,string SearchText);

internal static class RecognitionLanguages
{
    // The installed multilingual Whisper small has the first 99 Whisper language tokens.
    private const string ModelLanguages="""
        en:english zh:chinese de:german es:spanish ru:russian ko:korean
        fr:french ja:japanese pt:portuguese tr:turkish pl:polish ca:catalan
        nl:dutch ar:arabic sv:swedish it:italian id:indonesian hi:hindi
        fi:finnish vi:vietnamese he:hebrew uk:ukrainian el:greek ms:malay
        cs:czech ro:romanian da:danish hu:hungarian ta:tamil no:norwegian
        th:thai ur:urdu hr:croatian bg:bulgarian lt:lithuanian la:latin
        mi:maori ml:malayalam cy:welsh sk:slovak te:telugu fa:persian
        lv:latvian bn:bengali sr:serbian az:azerbaijani sl:slovenian kn:kannada
        et:estonian mk:macedonian br:breton eu:basque is:icelandic hy:armenian
        ne:nepali mn:mongolian bs:bosnian kk:kazakh sq:albanian sw:swahili
        gl:galician mr:marathi pa:punjabi si:sinhala km:khmer sn:shona
        yo:yoruba so:somali af:afrikaans oc:occitan ka:georgian be:belarusian
        tg:tajik sd:sindhi gu:gujarati am:amharic yi:yiddish lo:lao
        uz:uzbek fo:faroese ht:haitian_creole ps:pashto tk:turkmen nn:nynorsk
        mt:maltese sa:sanskrit lb:luxembourgish my:myanmar bo:tibetan tl:tagalog
        mg:malagasy as:assamese tt:tatar haw:hawaiian ln:lingala ha:hausa
        ba:bashkir jw:javanese su:sundanese
        """;

    private static readonly RecognitionLanguage Cantonese=new("yue","粤语","粤语 廣東話 广东话 Cantonese yue");
    internal static IReadOnlyList<RecognitionLanguage> All {get;}=BuildChoices();
    internal static IReadOnlyList<RecognitionLanguage> AlignedSources {get;}=
        [Get("zh"),Cantonese,Get("en"),Get("ja"),Get("ko"),
         Get("fr"),Get("de"),Get("es"),Get("ru"),Get("pt"),Get("it")];
    internal static IReadOnlyList<RecognitionLanguage> LiveSources {get;}=
        [All[0],..AlignedSources];
    internal static IReadOnlyList<RecognitionLanguage> CaptionTargets {get;}=
        [new("original","原文","原文 保留原语 original"),new("zh","简体中文","简体中文 普通话 Chinese zh"),
         AlignedSources[1],..All.Skip(1).Where(item=>item.Code!="zh")];
    internal static IReadOnlyList<RecognitionLanguage> AlignedTargets {get;}=
        [CaptionTargets[0],CaptionTargets[1],..AlignedSources.Skip(1)];

    internal static RecognitionLanguage Get(string? code)=>All.FirstOrDefault(
        choice=>choice.Code.Equals(code,StringComparison.OrdinalIgnoreCase))??
        (string.Equals(code,"yue",StringComparison.OrdinalIgnoreCase)?Cantonese:All[0]);

    internal static string Normalize(string? code)=>Get(code).Code;
    internal static string WhisperCode(string? code)=>Normalize(code) is "yue"?"zh":Normalize(code);
    internal static RecognitionLanguage AlignedSource(string? code)=>
        AlignedSources.FirstOrDefault(item=>item.Code.Equals(code,StringComparison.OrdinalIgnoreCase))??AlignedSources[0];
    internal static RecognitionLanguage LiveSource(string? code)=>
        LiveSources.FirstOrDefault(item=>item.Code.Equals(code,StringComparison.OrdinalIgnoreCase))??LiveSources[0];
    internal static RecognitionLanguage CaptionTarget(string? code)=>CaptionTargets.FirstOrDefault(
        choice=>choice.Code.Equals(code,StringComparison.OrdinalIgnoreCase))??CaptionTargets[0];

    internal static bool UsesCaptionAi(string source,string target)=>
        target!="original"&&source!=target;

    private static RecognitionLanguage[] BuildChoices()
    {
        var common=new Dictionary<string,string>
        {
            ["zh"]="中文", ["en"]="英语", ["ja"]="日语", ["ko"]="韩语", ["fr"]="法语",
            ["de"]="德语", ["es"]="西班牙语", ["ru"]="俄语", ["pt"]="葡萄牙语",
            ["it"]="意大利语", ["vi"]="越南语", ["th"]="泰语", ["ar"]="阿拉伯语"
        };
        var choices=new List<RecognitionLanguage>();
        foreach(string entry in ModelLanguages.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries))
        {
            var pair=entry.Split(':',2);
            string code=pair[0], english=CultureInfo.InvariantCulture.TextInfo.ToTitleCase(pair[1].Replace('_',' '));
            string cultureCode=code=="jw"?"jv":code;
            string display=english,native=english;
            try
            {
                var culture=CultureInfo.GetCultureInfo(cultureCode);
                if(!culture.EnglishName.Equals(cultureCode,StringComparison.OrdinalIgnoreCase) &&
                    !culture.EnglishName.StartsWith("Unknown",StringComparison.OrdinalIgnoreCase))
                {
                    display=culture.DisplayName;
                    native=culture.NativeName;
                }
            }
            catch(CultureNotFoundException) {}
            var label=common.GetValueOrDefault(code,display);
            choices.Add(new RecognitionLanguage(code,label,$"{label} {native} {english} {code}"));
        }
        var byCode=choices.ToDictionary(item=>item.Code);
        return [new("auto","自动检测","自动检测 auto"),..common.Keys.Select(code=>byCode[code]),
            ..choices.Where(item=>!common.ContainsKey(item.Code)).OrderBy(item=>item.Label,StringComparer.CurrentCulture)];
    }
}
