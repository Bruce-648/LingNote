using System.Windows.Threading;

namespace LingNote;

public partial class MainWindow
{
    private readonly Dictionary<string,string> captionTranslations=new(StringComparer.Ordinal);
    private readonly HashSet<string> captionTranslationInFlight=new(StringComparer.Ordinal);
    private readonly Dictionary<string,int> captionTranslationRetries=new(StringComparer.Ordinal);
    private readonly SemaphoreSlim captionTranslationSlots=new(3,3);
    private CancellationTokenSource? captionTranslationRun;
    private Preferences? captionTranslationConfig;
    private ILocalTranslator? localCaptionTranslator;
    private RecognitionLanguage? captionTranslationTarget;
    private string captionTranslationMessage="";
    private string captionLastTranslation="";
    private string liveDraftSource="";
    private string liveDraftTranslation="";
    private double lastTranslatedUtteranceSeconds=-1;
    private DateTime lastDraftDispatchAt=DateTime.MinValue;
    private int draftTranslationGeneration;
    private bool captionTranslationWorking;

    private void StartCaptionTranslation(string source,RecognitionLanguage target)
    {
        captionTranslationMessage="";
        liveDraftSource="";
        liveDraftTranslation="";
        lastDraftDispatchAt=DateTime.MinValue;
        captionTranslationInFlight.Clear();
        captionTranslationRetries.Clear();
        if(!RecognitionLanguages.UsesCaptionAi(source,target.Code)) return;

        // 1. Check 0-VRAM local Bergamot/MarianMT NMT when mode is "local_nmt" or "auto" (if installed).
        string mode=string.IsNullOrWhiteSpace(prefs.CaptionTranslationMode)?"auto":prefs.CaptionTranslationMode;
        if(mode is "local_nmt" or "auto" && LocalTranslationModels.CanTranslateLocally(source,target.Code))
        {
            var pair=LocalTranslationModels.FindPair(source,target.Code)!;
            localCaptionTranslator=LocalTranslationModels.CreateTranslator(pair,target.Code);
        }
        if(mode=="local_nmt")
        {
            if(localCaptionTranslator==null)
            {
                captionTranslationMessage="未检测到本地 0 显存翻译语对，请在「设置 → 语音与字幕」导入 Bergamot 模型或切换为自动模式。";
                return;
            }
            captionTranslationTarget=target;
            captionTranslationRun=new CancellationTokenSource();
            return;
        }

        // 2. Cloud / local-HTTP fast translation: in "auto" mode, pairs with local Bergamot for dual-track
        //    (30ms local draft + high-accuracy cloud final); in "cloud_llm" mode, handles both draft and final.
        string baseUrl=string.IsNullOrWhiteSpace(prefs.CaptionTranslationBaseUrl)?prefs.BaseUrl:prefs.CaptionTranslationBaseUrl.Trim();
        string model=string.IsNullOrWhiteSpace(prefs.CaptionTranslationModel)?prefs.Model:prefs.CaptionTranslationModel.Trim();
        string encKey=StreamingAsrRouter.ResolveTranslationEncryptedKey(prefs,baseUrl);
        bool loopback=StreamingAsrRouter.IsLoopbackUrl(baseUrl);
        bool hasCloud=(loopback||!string.IsNullOrWhiteSpace(encKey))&&!string.IsNullOrWhiteSpace(model);
        if(hasCloud)
        {
            captionTranslationConfig=new Preferences
            {
                BaseUrl=baseUrl, Model=model, EncryptedKey=encKey,
                ThinkingMode="none", ThinkingProtocol=prefs.ThinkingProtocol, Stream=true
            };
        }

        if(localCaptionTranslator==null&&captionTranslationConfig==null)
        {
            captionTranslationMessage="请先在「设置 → AI 连接」配置翻译服务，或导入本地离线翻译模型。当前显示原文字幕。";
            return;
        }
        captionTranslationTarget=target;
        captionTranslationRun=new CancellationTokenSource();
    }

    private void StopCaptionTranslation()
    {
        var run=captionTranslationRun;
        captionTranslationRun=null;
        captionTranslationWorking=false;
        captionTranslationInFlight.Clear();
        captionTranslationRetries.Clear();
        liveDraftSource="";
        liveDraftTranslation="";
        lastTranslatedUtteranceSeconds=-1;
        run?.Cancel();
        run?.Dispose();
        localCaptionTranslator?.Dispose();
        localCaptionTranslator=null;
        captionTranslationConfig=null;
    }

    private string? CaptionTranslation(CaptionLine line)=>
        !string.IsNullOrWhiteSpace(line.Translation)?line.Translation:captionTranslations.GetValueOrDefault(line.Text);

    private string? CarryoverDraftTranslation(CaptionLine line)
    {
        if(liveDraftTranslation.Length==0||liveDraftSource.Length==0) return null;
        if(IsSameGrowingUtterance(liveDraftSource,line.Text)||IsOverlappingCaption(liveDraftSource,line.Text))
            return liveDraftTranslation;
        return null;
    }

    private string? LiveDraftTranslationFor(CaptionLine? draft)
    {
        if(draft==null) return null;
        if(!string.IsNullOrWhiteSpace(draft.Translation)) return draft.Translation;
        if(captionTranslations.TryGetValue(draft.Text,out var exact)) return exact;
        // Keep displaying the live translation of the growing sentence instead of wiping to null on every new word!
        if(liveDraftTranslation.Length>0 && IsSameGrowingUtterance(liveDraftSource,draft.Text))
            return liveDraftTranslation;
        return null;
    }

    private static bool IsSameGrowingUtterance(string previous,string current)
    {
        if(string.IsNullOrWhiteSpace(previous)||string.IsNullOrWhiteSpace(current)) return false;
        int prefix=Math.Min(4,Math.Min(previous.Length,current.Length));
        return current.StartsWith(previous[..prefix],StringComparison.OrdinalIgnoreCase)
            || previous.StartsWith(current[..prefix],StringComparison.OrdinalIgnoreCase);
    }

    private void RequestCaptionTranslation()
    {
        if(captionTranslationRun is not { } run||captionTranslationTarget is not { } target) return;
        if(localCaptionTranslator==null&&captionTranslationConfig==null) return;

        // 1. Dispatch untranslated finalized lines (scan last 30 rows, newest first) so no sentence is ever left behind.
        int dispatched=0;
        for(int i=captionRows.Count-1;i>=Math.Max(0,captionRows.Count-30)&&dispatched<2;i--)
        {
            var row=captionRows[i];
            string key=row.Line.Text;
            if(row.Translation!=null&&row.TranslationConfirmed) continue;
            if(captionTranslations.TryGetValue(key,out var cached))
            {
                captionRows[i]=row with {Translation=cached,TranslationConfirmed=true};
                continue;
            }
            if(captionTranslationInFlight.Contains(key)) continue;
            if(captionTranslationRetries.GetValueOrDefault(key)>=3) continue;
            if(captionTranslationInFlight.Count>=3) break;
            DispatchSingleTranslation(run,captionTranslationConfig,localCaptionTranslator,target,key,isDraft:false,generation:0);
            dispatched++;
        }

        // 2. Real-time rolling draft translation: ultra-fast refresh (~160ms for local Bergamot, ~400ms for cloud).
        if(captionDraft is { } draft && ShouldTranslateDraft(draft.Text) &&
           !captionTranslations.ContainsKey(draft.Text) && !captionTranslationInFlight.Contains(draft.Text) &&
           captionTranslationInFlight.Count<3)
        {
            bool sameSentence=IsSameGrowingUtterance(liveDraftSource,draft.Text);
            if(!sameSentence && localCaptionTranslator==null) liveDraftTranslation="";
            liveDraftSource=draft.Text;
            lastDraftDispatchAt=DateTime.UtcNow;
            int gen=Interlocked.Increment(ref draftTranslationGeneration);
            DispatchSingleTranslation(run,captionTranslationConfig,localCaptionTranslator,target,draft.Text,isDraft:true,generation:gen);
        }
    }

    private bool ShouldTranslateDraft(string text)
    {
        string trimmed=text.Trim();
        bool mostlyAscii=trimmed.Count(c=>c<=127)>trimmed.Length/2;
        int minChars=mostlyAscii?10:3;
        if(trimmed.Length<minChars) return false;
        if(string.Equals(trimmed,liveDraftSource,StringComparison.Ordinal)) return false;
        bool newSentence=!IsSameGrowingUtterance(liveDraftSource,trimmed);
        if(newSentence) return !mostlyAscii||trimmed.Contains(' ');

        int growth=trimmed.Length-liveDraftSource.Length;
        double ms=(DateTime.UtcNow-lastDraftDispatchAt).TotalMilliseconds;
        bool endsClause=trimmed.EndsWith('，')||trimmed.EndsWith(',')||trimmed.EndsWith('。')||trimmed.EndsWith('.')||
                        trimmed.EndsWith('？')||trimmed.EndsWith('?')||trimmed.EndsWith('！')||trimmed.EndsWith('!')||
                        trimmed.EndsWith('；')||trimmed.EndsWith(';');
        if(localCaptionTranslator!=null)
            return (endsClause && growth>=2) || (growth>=3 && ms>=160) || growth>=6;
        return (endsClause && growth>=3) || (growth>=5 && ms>=400) || growth>=10;
    }

    private void DispatchSingleTranslation(CancellationTokenSource run,Preferences? config,ILocalTranslator? local,
        RecognitionLanguage target,string sourceText,bool isDraft,int generation)
    {
        captionTranslationInFlight.Add(sourceText);
        captionTranslationWorking=captionTranslationInFlight.Count>0;
        var context=captionRows.TakeLast(3).Select(r=>r.Line.Text).Where(t=>t!=sourceText).ToArray();
        var glossary=prefs.GlossaryTerms();
        var token=run.Token;

        _ = Task.Run(async ()=>
        {
            bool acquired=false;
            try
            {
                await captionTranslationSlots.WaitAsync(token).ConfigureAwait(false);
                acquired=true;
                using var request=CancellationTokenSource.CreateLinkedTokenSource(token);
                request.CancelAfter(TimeSpan.FromSeconds(isDraft?10:25));
                string translation;
                // Dual-track: use fast local NMT for rolling drafts (if available), and high-accuracy cloud AI for finalized lines (with local fallback).
                bool useLocal=(isDraft&&local!=null)||config==null;
                if(useLocal&&local!=null)
                {
                    translation=await local.TranslateAsync(sourceText,request.Token).ConfigureAwait(false);
                }
                else
                {
                    try
                    {
                        translation=await ai.TranslateCaption(config!,target,sourceText,request.Token,context,glossary,
                            partial=>
                            {
                                Dispatcher.BeginInvoke(()=>
                                {
                                    if(captionTranslationRun!=run) return;
                                    if(isDraft)
                                    {
                                        if(generation!=Volatile.Read(ref draftTranslationGeneration)) return;
                                        if(partial.Length>=liveDraftTranslation.Length)
                                        {
                                            liveDraftTranslation=partial;
                                            captionLastTranslation=partial;
                                            RenderCaptionState();
                                        }
                                    }
                                    else
                                    {
                                        // Stream cloud translation tokens live into the finalized row so users see output in ~300ms.
                                        bool changed=false;
                                        for(int i=captionRows.Count-1;i>=Math.Max(0,captionRows.Count-8);i--)
                                        {
                                            if(captionRows[i].Line.Text==sourceText && !captionRows[i].TranslationConfirmed)
                                            {
                                                if(partial.Length>=(captionRows[i].Translation?.Length??0))
                                                {
                                                    captionRows[i]=captionRows[i] with {Translation=partial};
                                                    changed=true;
                                                }
                                            }
                                        }
                                        if(changed) RenderCaptionState();
                                    }
                                },DispatcherPriority.Background);
                            }).ConfigureAwait(false);
                    }
                    catch when(!isDraft&&local!=null&&!token.IsCancellationRequested)
                    {
                        translation=await local.TranslateAsync(sourceText,request.Token).ConfigureAwait(false);
                    }
                }
                token.ThrowIfCancellationRequested();
                await Dispatcher.InvokeAsync(()=>
                {
                    if(captionTranslationRun!=run) return;
                    if(isDraft && generation!=Volatile.Read(ref draftTranslationGeneration)) return;
                    ApplyTranslationResult(sourceText,translation,isDraft);
                },DispatcherPriority.Background);
            }
            catch(OperationCanceledException) when(token.IsCancellationRequested) {}
            catch(Exception ex)
            {
                await Dispatcher.InvokeAsync(()=>
                {
                    if(captionTranslationRun!=run) return;
                    if(!isDraft)
                    {
                        int attempts=captionTranslationRetries.GetValueOrDefault(sourceText)+1;
                        captionTranslationRetries[sourceText]=attempts;
                        if(attempts>=3)
                            captionTranslationMessage="部分长句翻译超时，正在继续处理后续字幕。";
                    }
                    System.Diagnostics.Debug.WriteLine(ex.Message);
                },DispatcherPriority.Background);
            }
            finally
            {
                if(acquired) captionTranslationSlots.Release();
                await Dispatcher.InvokeAsync(()=>
                {
                    captionTranslationInFlight.Remove(sourceText);
                    if(captionTranslationRun==run)
                    {
                        captionTranslationWorking=captionTranslationInFlight.Count>0;
                        RenderCaptionState();
                        RequestCaptionTranslation();
                    }
                },DispatcherPriority.Background);
            }
        },token);
    }

    private void ApplyTranslationResult(string sourceText,string translation,bool isDraft)
    {
        if(string.IsNullOrWhiteSpace(translation)) return;
        captionTranslationMessage="";
        captionTranslationRetries.Remove(sourceText);
        if(captionTranslations.Count>=350) captionTranslations.Remove(captionTranslations.Keys.First());
        captionTranslations[sourceText]=translation;
        captionLastTranslation=translation;
        if(isDraft)
        {
            liveDraftTranslation=translation;
        }
        else
        {
            for(int i=0;i<captionRows.Count;i++)
                if(captionRows[i].Line.Text==sourceText)
                    captionRows[i]=captionRows[i] with {Translation=translation,TranslationConfirmed=true};
            // Remove consecutive near-duplicate translated rows (e.g. an early partial followed by full sentence).
            for(int i=captionRows.Count-1;i>0;i--)
            {
                var curr=captionRows[i];
                var prev=captionRows[i-1];
                if(curr.Translation!=null && prev.Translation!=null &&
                   curr.TranslationConfirmed && prev.TranslationConfirmed &&
                   Math.Abs(curr.Line.Seconds-prev.Line.Seconds)<16.0 &&
                   IsOverlappingCaption(prev.Translation,curr.Translation))
                {
                    if(curr.Translation.Length>=prev.Translation.Length)
                    {
                        captionRows[i-1]=curr with {Line=curr.Line with {Seconds=prev.Line.Seconds}};
                        captionRows.RemoveAt(i);
                    }
                    else
                    {
                        captionRows.RemoveAt(i);
                    }
                }
            }
        }
        RenderCaptionState();
    }
}
