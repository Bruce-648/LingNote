using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using LingNote;
using NAudio.Wave;

internal static class CaptionSampleChecks
{
    internal static async Task CheckAccuracy()
    {
        Environment.SetEnvironmentVariable("LINGNOTE_DATA",Path.Combine(AppContext.BaseDirectory,"caption-samples"));
        Paths.Init();
        string assets=Path.GetFullPath("assets");
        if(!Transcriber.ModelAvailable) File.Copy(Path.Combine(assets,"ggml-small.bin"),Paths.Model,true);
        using var transcriber=new Transcriber();
        const string expected="and so my fellow americans ask not what your country can do for you ask what you can do for your country";
        string english=await Stream("jfk.wav","en");
        string chinese=await Stream("chinese-lesson.wav","auto");
        var expectedWords=Words(expected);
        var actualWords=Words(english);
        int errors=Distance(expectedWords,actualWords);
        Console.WriteLine($"English JFK word errors: {errors}/{expectedWords.Length}");
        if(errors>2) throw new Exception("连续英语识别出现了重复或漏词");
        if(!chinese.Contains("网络协议")||!chinese.Contains("语义")||chinese.Split("网络协议").Length!=2)
            throw new Exception("连续中文识别缺少术语或重复输出");
        var writtenChinese=await transcriber.Run(new AudioPart {File=Path.Combine(assets,"chinese-lesson.wav")},CancellationToken.None,language:"zh");
        Console.WriteLine("Full-window Chinese: "+writtenChinese);

        async Task<string> Stream(string filename,string language)
        {
            using var reader=new WaveFileReader(Path.Combine(assets,filename));
            var lines=new List<string>();
            var clock=Stopwatch.StartNew();
            var format=reader.WaveFormat;
            int reachingEnd=0;
            var settled=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var session=new LiveCaptionSession(transcriber,language,update=>
            {
                lines.AddRange(update.Final.Select(line=>line.Text));
                if(Volatile.Read(ref reachingEnd)!=0&&update.Waiting&&lines.Count>0) settled.TrySetResult();
            },
                error=>Console.WriteLine("ASR error: "+error));
            try
            {
                var buffer=new byte[format.AverageBytesPerSecond/10/format.BlockAlign*format.BlockAlign];
                int count;
                double offset=0;
                while((count=reader.Read(buffer,0,buffer.Length))>0) await Feed(count);
                Volatile.Write(ref reachingEnd,1);
                Array.Clear(buffer);
                for(int i=0;i<17;i++) await Feed(buffer.Length);
                await Task.WhenAny(settled.Task,Task.Delay(6500));
                async Task Feed(int length)
                {
                    session.Push(format,buffer,0,length,offset);
                    offset+=(double)length/format.AverageBytesPerSecond;
                    var remaining=TimeSpan.FromSeconds(offset)-clock.Elapsed;
                    if(remaining>TimeSpan.Zero) await Task.Delay(remaining);
                }
            }
            finally {await session.StopAsync();}
            Console.WriteLine($"{language}: {string.Join(" | ",lines)}");
            return string.Join(" ",lines);
        }

        static string[] Words(string text)=>System.Text.RegularExpressions.Regex.Matches(text.ToLowerInvariant(),"[a-z]+")
            .Select(match=>match.Value).ToArray();
        static int Distance(string[] a,string[] b)
        {
            int[] row=Enumerable.Range(0,b.Length+1).ToArray();
            for(int i=1;i<=a.Length;i++)
            {
                int diagonal=row[0];
                row[0]=i;
                for(int j=1;j<=b.Length;j++)
                {
                    int previous=row[j];
                    row[j]=Math.Min(Math.Min(row[j-1],previous)+1,diagonal+(a[i-1]==b[j-1]?0:1));
                    diagonal=previous;
                }
            }
            return row[^1];
        }
    }

    internal static async Task CheckTranslationRequest()
    {
        CheckChineseAgreement();
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var portReservation=new TcpListener(IPAddress.Loopback,0);
        portReservation.Start();
        int port=((IPEndPoint)portReservation.LocalEndpoint).Port;
        portReservation.Stop();
        using var listener=new HttpListener();
        string address=$"http://127.0.0.1:{port}/";
        listener.Prefixes.Add(address);
        listener.Start();
        var response=Serve();
        var preferences=new Preferences {BaseUrl=address,Model="caption-fixture",Stream=false};
        preferences.SetKey("local-test");
        var target=RecognitionLanguages.CaptionTarget("zh");
        string result=await new NoteService().TranslateCaption(preferences,target,"Start of a frame.",timeout.Token);
        await response;
        if(result!="一帧的起始位置。") throw new Exception("未返回字幕译文："+result);
        Console.WriteLine("PASS: 英文字幕通过本机模拟 AI 请求得到中文译文");

        async Task Serve()
        {
            var request=await listener.GetContextAsync().WaitAsync(timeout.Token);
            using var response=request.Response;
            using var body=await JsonDocument.ParseAsync(request.Request.InputStream,cancellationToken:timeout.Token);
            var messages=body.RootElement.GetProperty("messages");
            if(messages.GetArrayLength()!=2 ||
                !messages[0].GetProperty("content").GetString()!.Contains("Simplified Chinese (zh-CN)") ||
                messages[1].GetProperty("content").GetString()!="Start of a frame.")
            {
                response.StatusCode=400;
                throw new Exception("目标语言或发送内容有误");
            }
            byte[] bytes=Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                {choices=new[]{new {message=new {content="一幀的起始位置。"}}}}));
            response.ContentType="application/json";
            await response.OutputStream.WriteAsync(bytes,timeout.Token);
        }
    }

    private static void CheckChineseAgreement()
    {
        const string original="網路協定與資料傳輸 TCP/IP v6";
        const string simplified="网路协定与资料传输 TCP/IP v6";
        var traditional=new CaptionSegment(0.3,1.4,original,"zh");
        var auto=new CaptionAgreement("auto",false);
        var draft=auto.Apply([traditional],0,1.6,false,false,false);
        var final=auto.Apply([traditional],0,2.3,false,false,false);
        if(draft.Draft?.Text!=simplified||final.Final.Single().Text!=simplified)
            throw new Exception("自动识别的中文临时与确认字幕必须都是简体");
        var fixedChinese=new CaptionAgreement("zh",false);
        if(fixedChinese.Apply([traditional with {Language=""}],0,2.1,true,false,false).Final.Single().Text!=simplified)
            throw new Exception("指定中文时也应转换繁体字幕");
        var japanese=new CaptionAgreement("ja",false);
        const string kanji="國際規格";
        if(japanese.Apply([new CaptionSegment(0.3,1.4,kanji,"ja")],0,2.1,true,false,false).Final.Single().Text!=kanji)
            throw new Exception("日语汉字应保持原有字形");
        for(int i=1;i<=4096;i++)
        {
            string suffix=new string((char)('a'+i%26),i%21);
            if(ChineseCaptionText.Simplify("網頁與檔案"+suffix)!="网页与档案"+suffix)
                throw new Exception("简繁转换结果包含多余字符");
        }
        Console.WriteLine("PASS: 自动识别和指定中文的字幕转为简体，保留英文、数字和日语原字形");
    }

    internal static async Task Run()
    {
        var root=Path.Combine(AppContext.BaseDirectory,"caption-samples");
        Environment.SetEnvironmentVariable("LINGNOTE_DATA",root);
        Paths.Init();
        var assets=Path.GetFullPath("assets");
        if(!Transcriber.ModelAvailable) File.Copy(Path.Combine(assets,"ggml-small.bin"),Paths.Model,true);
        using var transcriber=new Transcriber();
        await CheckSample("en","jfk.wav",text=>text.Contains("Americ",StringComparison.OrdinalIgnoreCase),24);
        await CheckSample("auto","chinese-lesson.wav",text=>text.Contains("网络")||text.Contains("網絡"));
        await CheckSample("zh","chinese-lesson.wav",text=>text.Contains("network",StringComparison.OrdinalIgnoreCase),translateToEnglish:true);
        string chinese=await transcriber.Run(new AudioPart {File=Path.Combine(assets,"chinese-lesson.wav")},CancellationToken.None,language:"zh");
        if(!chinese.Contains("网络")&&!chinese.Contains("網絡")) throw new Exception("Chinese transcription missing expected term: "+chinese);
        Console.WriteLine("PASS: 指定中文的正式转写");

        async Task CheckSample(string language,string file,Func<string,bool> expected,double duration=0,bool translateToEnglish=false)
        {
            using var reader=new WaveFileReader(Path.Combine(assets,file));
            var received=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first=new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
            var current=new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
            var clock=Stopwatch.StartNew();
            var session=new LiveCaptionSession(transcriber,language,update=>
            {
                string text=string.Join(" ",update.Final.Select(line=>line.Text).Append(update.Draft?.Text??"")).Trim();
                if(text.Length==0) return;
                if(first.TrySetResult(clock.Elapsed.TotalSeconds)) Console.WriteLine($"{language}{(translateToEnglish?" → en":"")} 首条滚动字幕：{clock.Elapsed.TotalSeconds:F2}s");
                if(expected(text)) received.TrySetResult();
                double latest=update.Draft?.Seconds??update.Final.LastOrDefault()?.Seconds??0;
                if(duration>0&&latest>=duration-6) current.TrySetResult(clock.Elapsed.TotalSeconds-latest);
            },message=>received.TrySetException(new Exception(message)),translateToEnglish);
            try
            {
                var format=reader.WaveFormat;
                var chunk=new byte[format.AverageBytesPerSecond/10/format.BlockAlign*format.BlockAlign];
                int count;
                double offset=0;
                while(true)
                {
                    count=reader.Read(chunk,0,chunk.Length);
                    if(count==0)
                    {
                        if(offset>=duration) break;
                        reader.Position=0;
                        continue;
                    }
                    session.Push(format,chunk,0,count,offset);
                    offset+=(double)count/format.AverageBytesPerSecond;
                    var wait=TimeSpan.FromSeconds(offset)-clock.Elapsed;
                    if(wait>TimeSpan.Zero) await Task.Delay(wait);
                    if(offset>=duration&&received.Task.IsCompleted) break;
                }
                await received.Task.WaitAsync(TimeSpan.FromSeconds(8));
                Console.WriteLine("PASS: "+language+" 滚动字幕识别出样本关键词");
                if(duration>0)
                {
                    double age=await current.Task.WaitAsync(TimeSpan.FromSeconds(4));
                    if(age>8) throw new Exception($"滚动字幕追赶超时：{age:F2}s");
                    Console.WriteLine($"PASS: 连续输入 {duration:F0}s 后，字幕仍更新到最近音频");
                }
            }
            finally {await session.StopAsync();}
        }
    }
}
