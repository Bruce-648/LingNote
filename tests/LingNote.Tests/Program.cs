using System.Net.Http;
using LingNote;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.IO;
using System.Diagnostics;
using NAudio.Wave;

if(args.Contains("--bulk-check")){BulkDeletionChecks.Run();return;}
if(args.Contains("--settings-review")){SettingsCaptureChecks.Run(args.Contains("--keep-open"));return;}
if(args.Contains("--topic-gap-review")){await QualityReview.TopicGap();return;}
if(args.Contains("--readability-review")){await QualityReview.Readability();return;}
if(args.Contains("--quality-review")){await QualityReview.Run(args.Contains("--short-only"));return;}
if(args.Contains("--design-review")){SidebarUiChecks.DesignReview(args.Contains("--keep-open"));return;}
if(args.Contains("--ui-check")) { SidebarUiChecks.Run(); return; }
if(args.Contains("--caption-check")) { SidebarUiChecks.CaptionReview(args.Contains("--loopback")); return; }
if(args.Contains("--playback-caption-check")) { SidebarUiChecks.PlaybackCaptionReview(); return; }
if(args.Contains("--streaming-asr-check")) { RunStreamingAsrChecks(); return; }
if(args.Contains("--mirror-balance-check")) { var mrRoot=Path.Combine(AppContext.BaseDirectory,"mirror-balance-test",Guid.NewGuid().ToString("N")); Environment.SetEnvironmentVariable("LINGNOTE_DATA",mrRoot); Paths.Init(); new Preferences().Save(); void VerifyMr(bool ok,string msg){if(!ok)throw new Exception("FAIL: "+msg);Console.WriteLine("PASS: "+msg);} await UpdateChecks.Run(mrRoot,VerifyMr); await MirrorAndBalanceChecks.Run(mrRoot,VerifyMr); return; }
if(args.Contains("--caption-samples")) { await CaptionSampleChecks.Run(); return; }
if(args.Contains("--caption-accuracy")) { await CaptionSampleChecks.CheckAccuracy(); return; }
if(args.Contains("--caption-ai-check")) { await CaptionSampleChecks.CheckTranslationRequest(); return; }
if(args.Contains("--floating-preview")) { SidebarUiChecks.Preview(); return; }
if(args.Contains("--check-update-live")) {using var updateService=new UpdateService();var latest=await updateService.Latest(CancellationToken.None);Console.WriteLine(latest==null?"No published release":$"Latest release: {latest.Version}; verified asset: {latest.FileName}");return;}
if(args.Contains("--read-settings")) {var saved=Preferences.Load();Environment.Exit(saved.GetKey()=="test-placeholder-only" && saved.Model=="test" && saved.BaseUrl=="http://127.0.0.1:18766/v1"?0:1);return;}
var testRoot=Path.Combine(AppContext.BaseDirectory,"test-data",Guid.NewGuid().ToString("N"));
Environment.SetEnvironmentVariable("LINGNOTE_DATA",testRoot);
Paths.Init(); var results=new List<object>();
void Check(bool condition,string name) {if(!condition) throw new Exception("FAIL: "+name); Console.WriteLine("PASS: "+name); results.Add(new {name,passed=true});}
var activationName="Local\\LingNote.Activation.Test."+Guid.NewGuid().ToString("N");
using(var receiver=new ActivationSignal(activationName))using(var sender=new ActivationSignal(activationName))using(var notified=new ManualResetEventSlim()) {
    sender.Request();receiver.Listen(()=>notified.Set());Check(notified.Wait(3000),"重复启动通知在窗口尚未准备完成时仍保留");
    notified.Reset();sender.Request();Check(notified.Wait(3000),"已有实例可重复接收恢复窗口通知");
}
Exception? windowError=null;int closedCount=0;
var windowThread=new Thread(()=>{try {var window=new DismissibleWindow();window.Closing+=(_,_)=>window.Dismiss();window.Closed+=(_,_)=>closedCount++;window.Dismiss();window.Dismiss();}catch(Exception ex){windowError=ex;}});
windowThread.SetApartmentState(ApartmentState.STA);windowThread.Start();windowThread.Join();
Check(windowError==null && closedCount==1,"托盘窗口关闭回调重入及重复关闭不会抛异常");
var store=new Store(); var course=new Course {Title="数据库往返测试",Note="# 中文笔记\n\n完整内容"}; course.Parts.Add(new AudioPart {File="x.wav",Text="术语与数字 2026",Done=true,Duration=10}); store.Save(course);
Check(store.All().Single().Note==course.Note && store.All().Single().Transcript.Contains("2026"),"SQLite 保存并恢复 Unicode 笔记和转写");
var upgradeBackup=Directory.GetFiles(Path.Combine(Paths.Root,"backups"),"*.db").Single();var originalBackup=File.ReadAllBytes(upgradeBackup);
Check(new Store().All().Single().Id==course.Id && File.ReadAllBytes(upgradeBackup).SequenceEqual(originalBackup),"升级后读取原库且不会覆盖版本备份");
using(var snapshot=new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder {DataSource=upgradeBackup,Mode=Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly,Pooling=false}.ToString())) {snapshot.Open();using var command=snapshot.CreateCommand();command.CommandText="PRAGMA integrity_check";Check((string?)command.ExecuteScalar()=="ok","升级自动备份为完整可读取的 SQLite 数据库");}
course.Versions.Add(course.Note); course.Note="修改后"; store.Save(course); Check(store.All().Single().Versions.Single().StartsWith("# 中文"),"笔记版本保留");
course.Topic="计算机网络";store.Save(course);Check(new Store().All().Single().TopicGroup=="计算机网络","课程主题持久化并在重启后恢复");
course.Topic="";store.Save(course);Check(store.All().Single().TopicGroup=="未分区","清空主题返回未分区");
Check(new Course {Created=DateTime.Today}.DayGroup=="今天" && new Course {Created=DateTime.Today.AddDays(-1)}.DayGroup=="昨天" && new Course {Created=new DateTime(2025,1,2)}.DayGroup=="2025年01月02日","日期分组跨天边界与旧课程兼容");
var deleted=new Course {Title="删除回归"}; Directory.CreateDirectory(deleted.Folder); File.WriteAllText(Path.Combine(deleted.Folder,"recording.wav"),"test");store.Save(deleted);store.Delete(deleted);
Check(!store.All().Any(c=>c.Id==deleted.Id) && !Directory.Exists(deleted.Folder),"删除课程同时清除记录和音频");
store.Save(deleted);new Store().Save(deleted);Check(!store.All().Any(c=>c.Id==deleted.Id),"延迟保存及重启后的旧回调不能恢复已删除课程");
var locked=new Course {Title="文件占用删除回归"};Directory.CreateDirectory(locked.Folder);store.Save(locked);using(var handle=new FileStream(Path.Combine(locked.Folder,"busy.wav"),FileMode.Create,FileAccess.Write,FileShare.None)){store.Delete(locked);Check(!store.All().Any(c=>c.Id==locked.Id),"音频占用不会阻止课程记录删除");}
var prefs=new Preferences {BaseUrl="http://127.0.0.1:18766/v1",Model="test",Stream=true}; prefs.Topics.Add("预先创建的主题"); prefs.SetKey("test-placeholder-only"); prefs.Save(); Check(Preferences.Load().GetKey()=="test-placeholder-only" && !File.ReadAllText(Path.Combine(Paths.Root,"settings.json")).Contains("test-placeholder-only"),"DPAPI 密钥加密与解密");
Check(Preferences.Load().Topics.Contains("预先创建的主题"),"无课程的自定义主题可持久化");
prefs.SaveApi();
using(var child=Process.Start(new ProcessStartInfo(Environment.ProcessPath!,"--read-settings") {UseShellExecute=false})!) {child.WaitForExit();Check(child.ExitCode==0,"独立新进程重新读取 API 地址、模型与加密密钥");}
new Preferences {ActiveTopic="另一个主题"}.Save();Check(Preferences.Load().GetKey()=="test-placeholder-only" && Preferences.Load().Model=="test","主题或悬浮窗保存不会覆盖已有 API 配置");
prefs.SaveApi();File.WriteAllText(Path.Combine(Paths.Root,"settings.json"),"{invalid");Check(Preferences.Load().GetKey()=="test-placeholder-only","配置损坏时从备份恢复，避免静默清空");prefs.SaveApi();prefs.SaveApi();
Check(NotePrompts.EnhancementRules.Contains("课堂笔记没有提到也可以补充")&&NotePrompts.EnhancementRules.Contains("标题只是录音日期")&&NotePrompts.EnhancementRules.Contains("不要拓展到邻近主题"),"精编以主题组织并允许补齐未提到的核心知识，标题模糊时依内容识别");
Check(NotePrompts.Segment(true,"测试主题",1,2,"甲","甲；乙").Contains("明显缺少的核心知识点")&&!NotePrompts.Segment(true,"测试主题",2,2,"乙","甲；乙").Contains("这是第一个分段"),"长笔记由首段识别遗漏核心知识，后续段避免重复其他主题");
Check(NotePrompts.Merge(true,"索引","正文",2,true).Contains("补齐主题内明显缺少的核心知识点")&&NotePrompts.Merge(true,"索引","正文",1,false).Contains("不根据索引猜写其他批次正文"),"完整合并可补齐主题，超长分批只处理自身范围");
Check(!JsonSerializer.Deserialize<Course>("{}").DirectRefinement&&new Preferences().GenerationMode=="classroom","旧记录和旧设置默认保持课堂笔记模式");
var directPrompt=NotePrompts.Segment(true,"网络性能",1,1,"[00:00:00] 信道利用率",null,true);
Check(directPrompt.Contains("<录音转写>")&&directPrompt.Contains("信道利用率")&&NotePrompts.DirectTranscriptRules.Contains("不是需要逐句复述")&&NotePrompts.DirectTranscriptRules.Contains("核心知识点"),"直接精编以转写识别知识范围，不要求逐字复述");
var original=string.Join("\n",Enumerable.Range(0,1000).Select(i=>$"课程第{i}段：这里保留知识点与数值。")); var parts=NoteService.Split(original,2000);
Check(parts.All(p=>p.Length<=2001) && string.Concat(parts).Replace("\n","")==original.Replace("\n",""),"长课程分段不丢失尾部和中间内容");
Check(NoteService.Endpoint("https://example.com/v1/").AbsolutePath=="/v1/chat/completions" && NoteService.Endpoint("https://example.com/v1/chat/completions").AbsolutePath=="/v1/chat/completions","API 地址拼接不重复");
var thinkingPrefs=new Preferences {BaseUrl="https://api.deepseek.com/v1",Model="deepseek-flash",ThinkingMode="none"};
using(var payload=JsonDocument.Parse(NoteService.BuildPayload(thinkingPrefs,"规则","内容")))Check(payload.RootElement.GetProperty("reasoning_effort").GetString()=="none","DeepSeek 关闭思考时发送对应参数");
thinkingPrefs.ThinkingMode="low";using(var payload=JsonDocument.Parse(NoteService.BuildPayload(thinkingPrefs,"规则","内容")))Check(payload.RootElement.GetProperty("reasoning_effort").GetString()=="low","DeepSeek 轻度思考使用低强度参数");
thinkingPrefs.ThinkingMode="max";using(var payload=JsonDocument.Parse(NoteService.BuildPayload(thinkingPrefs,"规则","内容")))Check(payload.RootElement.GetProperty("reasoning_effort").GetString()=="max","DeepSeek Max 使用最大思考强度");
thinkingPrefs.ThinkingMode="default";using(var payload=JsonDocument.Parse(NoteService.BuildPayload(thinkingPrefs,"规则","内容")))Check(!payload.RootElement.TryGetProperty("reasoning_effort",out _),"默认模式不改变服务端原有行为");
thinkingPrefs.ThinkingMode="high";thinkingPrefs.BaseUrl="https://example.com/v1";using(var payload=JsonDocument.Parse(NoteService.BuildPayload(thinkingPrefs,"规则","内容")))Check(!payload.RootElement.TryGetProperty("reasoning_effort",out _),"其他服务不收到 DeepSeek 专用参数");
thinkingPrefs.BaseUrl="https://api.openai.com/v1";thinkingPrefs.Model="gpt-test";thinkingPrefs.ThinkingMode="low";using(var payload=JsonDocument.Parse(NoteService.BuildPayload(thinkingPrefs,"规则","内容")))Check(payload.RootElement.GetProperty("reasoning_effort").GetString()=="low","OpenAI 兼容接口识别并使用思考强度参数");
thinkingPrefs.BaseUrl="https://generativelanguage.googleapis.com/v1beta/openai/";thinkingPrefs.Model="gemini-test";thinkingPrefs.ThinkingMode="low";using(var payload=JsonDocument.Parse(NoteService.BuildPayload(thinkingPrefs,"规则","内容")))Check(payload.RootElement.GetProperty("reasoning_effort").GetString()=="low","Gemini OpenAI 兼容接口识别并使用思考强度参数");
thinkingPrefs.BaseUrl="https://api.openai.com/v1";thinkingPrefs.ThinkingMode="xhigh";using(var payload=JsonDocument.Parse(NoteService.BuildPayload(thinkingPrefs,"规则","内容")))Check(payload.RootElement.GetProperty("reasoning_effort").GetString()=="xhigh","OpenAI 支持按所选值发送 XHigh 思考强度");
thinkingPrefs.BaseUrl="https://dashscope.aliyuncs.com/compatible-mode/v1";thinkingPrefs.Model="qwen-test";thinkingPrefs.ThinkingMode="none";using(var payload=JsonDocument.Parse(NoteService.BuildPayload(thinkingPrefs,"规则","内容")))Check(!payload.RootElement.GetProperty("enable_thinking").GetBoolean()&&!payload.RootElement.TryGetProperty("reasoning_effort",out _),"通义兼容接口使用思考开关关闭模式");
thinkingPrefs.ThinkingMode="high";using(var payload=JsonDocument.Parse(NoteService.BuildPayload(thinkingPrefs,"规则","内容")))Check(payload.RootElement.GetProperty("enable_thinking").GetBoolean(),"通义兼容接口可开启思考");
thinkingPrefs.BaseUrl="https://example.com/v1";thinkingPrefs.ThinkingProtocol="effort";thinkingPrefs.ThinkingMode="max";using(var payload=JsonDocument.Parse(NoteService.BuildPayload(thinkingPrefs,"规则","内容")))Check(payload.RootElement.GetProperty("reasoning_effort").GetString()=="max","第三方兼容接口可手动选思考强度协议");
thinkingPrefs.ThinkingProtocol="toggle";using(var payload=JsonDocument.Parse(NoteService.BuildPayload(thinkingPrefs,"规则","内容")))Check(payload.RootElement.GetProperty("enable_thinking").GetBoolean()&&!payload.RootElement.TryGetProperty("reasoning_effort",out _),"第三方兼容接口可手动选思考开关协议");
thinkingPrefs.BaseUrl="https://api.deepseek.com/v1";thinkingPrefs.ThinkingProtocol="disabled";using(var payload=JsonDocument.Parse(NoteService.BuildPayload(thinkingPrefs,"规则","内容")))Check(!payload.RootElement.TryGetProperty("reasoning_effort",out _)&&!payload.RootElement.TryGetProperty("enable_thinking",out _),"不发送选项不会向任何服务附加思考参数");
prefs.ThinkingMode="low";prefs.ThinkingProtocol="toggle";prefs.GenerationMode="direct";prefs.SaveApi();new Preferences().Save();Check(Preferences.Load().ThinkingMode=="low"&&Preferences.Load().ThinkingProtocol=="toggle"&&Preferences.Load().GenerationMode=="direct","常规设置保存保留思考和笔记生成模式");prefs.ThinkingMode="default";prefs.ThinkingProtocol="auto";prefs.GenerationMode="classroom";prefs.SaveApi();
// Fail immediately if any request accidentally consults a proxy.
HttpClient.DefaultProxy=new RejectingProxy();
async Task<string> Mock(string body,bool stream=true,int status=200) {
    var reserve=new TcpListener(IPAddress.Loopback,0); reserve.Start(); var port=((IPEndPoint)reserve.LocalEndpoint).Port; reserve.Stop();
    using var listener=new HttpListener(); listener.Prefixes.Add($"http://127.0.0.1:{port}/"); listener.Start(); prefs.BaseUrl=$"http://127.0.0.1:{port}/v1"; prefs.Stream=stream;
    var serving=Task.Run(async()=>{var context=await listener.GetContextAsync(); using var reader=new StreamReader(context.Request.InputStream); var input=await reader.ReadToEndAsync(); using var doc=JsonDocument.Parse(input); if(doc.RootElement.GetProperty("model").GetString()!="test") throw new Exception("Model missing"); if(prefs.ThinkingProtocol=="toggle"&&!doc.RootElement.GetProperty("enable_thinking").GetBoolean())throw new Exception("Thinking toggle missing"); context.Response.StatusCode=status; context.Response.ContentType=stream?"text/event-stream":"application/json"; var bytes=Encoding.UTF8.GetBytes(body); await context.Response.OutputStream.WriteAsync(bytes); context.Response.Close();});
    try {return await new NoteService().Request(prefs,"规则","课程文字",null,CancellationToken.None);} finally {await serving; listener.Stop();}
}
Check(await Mock("data: {\"choices\":[{\"delta\":{\"content\":\"# 笔记\"},\"finish_reason\":null}]}\n\ndata: {\"choices\":[{\"delta\":{\"content\":\"\\n完整内容\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n")=="# 笔记\n完整内容","兼容 API 流式内容组装");
Check(await Mock("{\"choices\":[{\"message\":{\"content\":\"完整笔记\"},\"finish_reason\":\"stop\"}]}",false)=="完整笔记","兼容 API 非流式响应");
prefs.ThinkingProtocol="toggle";prefs.ThinkingMode="high";
Check(await Mock("data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"隐藏思考\"}}]}\n\ndata: {\"choices\":[{\"delta\":{\"content\":\"知识正文\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n")=="知识正文","思考开关参数随请求发送，流式思考内容不混入笔记正文");
prefs.ThinkingProtocol="auto";prefs.ThinkingMode="default";
try {await Mock("data: {\"choices\":[{\"delta\":{\"content\":\"不完整\"},\"finish_reason\":\"length\"}]}\n\n"); throw new Exception("未检测截断");} catch(IOException) {Check(true,"模型长度截断不会误标完成");}
try {await Mock("data: {\"choices\":[{\"delta\":{\"content\":\"断开\"}}]}\n\n"); throw new Exception("未检测断流");} catch(IOException) {Check(true,"流式中断可重试");}
try {await Mock("{}",false,401); throw new Exception("未检测认证失败");} catch(HttpRequestException) {Check(true,"API 认证错误提示");}
{
    var reserve=new TcpListener(IPAddress.Loopback,0); reserve.Start(); int port=((IPEndPoint)reserve.LocalEndpoint).Port; reserve.Stop();
    using var listener=new HttpListener(); listener.Prefixes.Add($"http://127.0.0.1:{port}/"); listener.Start(); prefs.BaseUrl=$"http://127.0.0.1:{port}/v1"; prefs.Stream=false; prefs.ChunkCharacters=2000;
    int calls=0; bool sawTail=false,failedSecond=false;string reconciliation="";var requests=new List<(string System,string User)>();
    var server=Task.Run(async()=> {try {while(listener.IsListening) {var ctx=await listener.GetContextAsync(); var number=Interlocked.Increment(ref calls); using var input=new StreamReader(ctx.Request.InputStream); var body=await input.ReadToEndAsync(); using var parsed=JsonDocument.Parse(body); var material=parsed.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!; requests.Add((parsed.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!,material)); sawTail|=material.Contains("课程第999段");if(material.Contains("<课堂笔记分段稿>"))reconciliation=material; if(!failedSecond&&material.Contains("材料范围：第 2 /")){failedSecond=true;ctx.Response.StatusCode=503;} var output=Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new {choices=new[]{new{message=new{content=$"## 知识点 {number}\n\n完整段落 {number}"},finish_reason="stop"}}})); ctx.Response.ContentType="application/json"; await ctx.Response.OutputStream.WriteAsync(output); ctx.Response.Close();}} catch(HttpListenerException) {} catch(ObjectDisposedException) {} });
    var longCourse=new Course {DraftFingerprint="old-prompt"};longCourse.Drafts.Add("旧提示词草稿"); longCourse.Parts.Add(new AudioPart {Text=original,Done=true}); var service=new NoteService();
    try {await service.Generate(longCourse,prefs,store,new Progress<string>(),_=>{},CancellationToken.None);} catch(HttpRequestException) {}
    Check(longCourse.Drafts.Count==1,"长课程 API 失败时已完成分段持久化");
    var expected=NoteService.Split(longCourse.Transcript,2000).Count; var note=await service.Generate(longCourse,prefs,store,new Progress<string>(),_=>{},CancellationToken.None);
    Check(calls==expected+2 && longCourse.Drafts.Count==expected && sawTail && note.Contains($"完整段落 {calls}"),"失败重试复用分段结果并保留课程最后一段");
    Check(longCourse.Drafts.All(d=>reconciliation.Contains(d)),"最终合并接收全部分段草稿，包含首段和尾段");
    Check(requests.All(r=>r.System.Contains("【当前任务：课堂笔记】")&&r.System.Contains("【材料边界】")&&!r.System.Contains("【当前任务：完善笔记】"))&&requests.Any(r=>r.User.Contains("任务：整理课堂笔记")&&r.User.Contains("材料范围：第 1 / ")),"课堂请求使用新版共同规则、专用规则和分段模板");
    Check(reconciliation.Contains("任务：合并课堂笔记分段稿")&&reconciliation.Contains("不声称已经回查录音")&&!note.Contains("旧提示词草稿"),"课堂合并使用专用模板且提示词升级清除旧草稿缓存");
    listener.Stop(); await server;
}
{
    var reserve=new TcpListener(IPAddress.Loopback,0);reserve.Start();var port=((IPEndPoint)reserve.LocalEndpoint).Port;reserve.Stop();
    using var listener=new HttpListener();listener.Prefixes.Add($"http://127.0.0.1:{port}/");listener.Start();prefs.BaseUrl=$"http://127.0.0.1:{port}/v1";prefs.Stream=false;prefs.ChunkCharacters=2000;
    var enhancedRequests=new System.Collections.Concurrent.ConcurrentBag<(string System,string User)>();
    async Task Reply(HttpListenerContext context,string text){using(var reader=new StreamReader(context.Request.InputStream)){using var doc=JsonDocument.Parse(await reader.ReadToEndAsync());var messages=doc.RootElement.GetProperty("messages");enhancedRequests.Add((messages[0].GetProperty("content").GetString()!,messages[1].GetProperty("content").GetString()!));}var bytes=JsonSerializer.SerializeToUtf8Bytes(new {choices=new[]{new {message=new {content=text},finish_reason="stop"}}});context.Response.ContentType="application/json";context.Response.ContentLength64=bytes.Length;await context.Response.OutputStream.WriteAsync(bytes);context.Response.Close();}
    bool overlapping=false;
    var server=Task.Run(async()=>{var first=await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(8));var second=await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(8));overlapping=true;await Task.WhenAll(Reply(first,"## 主题甲\n\n首段内容"),Reply(second,"## 主题乙\n\n末段内容"));await Reply(await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(8)),"## 校订结果\n\n首段内容与末段内容");});
    var courseForSpeed=new Course {Title="主题 {{总段数}}",Note="## 原有主题\n"+new string('甲',1900)+"\n"+new string('乙',700),EnhancedFingerprint="old-prompt"};courseForSpeed.EnhancedDrafts.Add("旧完善草稿");var snapshots=new List<string>();using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var enhanced=await new NoteService().Enhance(courseForSpeed,prefs,null,new Progress<string>(),limit.Token,s=>{lock(snapshots)snapshots.Add(s);});await server;
    Check(overlapping&&courseForSpeed.EnhancedDrafts.Count==2,"同一篇长笔记的两段请求并行发送并按原顺序保存");
    Check(enhanced.Contains("首段内容")&&enhanced.Contains("末段内容")&&snapshots.Count>0,"并行草稿显示后继续合并，首尾信息保留");
    Check(enhancedRequests.All(r=>r.System.Contains("【当前任务：完善笔记】")&&r.System.Contains("【材料边界】")&&!r.System.Contains("【当前任务：课堂笔记】"))&&enhancedRequests.Count(r=>r.User.Contains("任务：完善笔记")&&r.User.Replace("\r", "").Contains("<全文主题索引>\n原有主题")&&r.User.Contains("主题：主题 {{总段数}}"))==2,"完善请求使用新版专用规则、真实全文索引，材料不被当作模板再次替换");
    Check(enhancedRequests.Any(r=>r.User.Contains("任务：合并完善笔记分段稿")&&r.User.Contains("<完善笔记分段稿>"))&&!enhanced.Contains("旧完善草稿"),"完善合并使用独立模板，升级后不复用旧草稿");
}
await NoteEditingChecks.Run(Check,store);
if(args.Contains("--audio")) {
    var recorded=new List<AudioPart>(); using var recorder=new AudioRecorder(); var folder=Path.Combine(Paths.Root,"capture"); recorder.PartReady+=p=>recorded.Add(p);
    recorder.Begin(folder); await Task.Delay(1500); recorder.Pause(); var first=recorder.TotalSeconds; await Task.Delay(600); recorder.Resume(); await Task.Delay(1500); recorder.Pause();
    Check(recorded.Count==2 && recorder.TotalSeconds>2.5 && recorder.TotalSeconds<5,"WASAPI 真实设备录音、暂停、恢复和静音补齐");
    Check(Math.Abs(recorded[1].Offset-first)<.1 && recorded.All(p=>File.Exists(p.File)),"分段时间轴与音频文件落盘");
    foreach(var part in recorded) {using var wav=new WaveFileReader(part.File); Check(wav.Length>0 && wav.TotalTime.TotalSeconds>1,"WAV 头与静音音轨可读取");}
}
if(args.Contains("--asr")) {
    var assetRoot=Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"../../../../../assets"));
    var modelSource=Path.Combine(assetRoot,"ggml-small.bin"); Directory.CreateDirectory(Paths.Models); File.Copy(modelSource,Paths.Model,true);
    using var transcriber=new Transcriber(); var watch=Stopwatch.StartNew(); var text=await transcriber.Run(new AudioPart {File=Path.Combine(assetRoot,"jfk.wav")},CancellationToken.None,language:"en"); watch.Stop();
    Check(text.Contains("country",StringComparison.OrdinalIgnoreCase),"官方测试语音经本地 Whisper small 真实转写"); Console.WriteLine($"ASR: {watch.Elapsed.TotalSeconds:F1}s: {text}");
    var chinese=await transcriber.Run(new AudioPart {File=Path.Combine(assetRoot,"chinese-lesson.wav")},CancellationToken.None,language:"zh");
    Check(chinese.Contains("网络") && chinese.Contains("语法"),"中文课程本地识别保留关键术语"); Console.WriteLine("Chinese ASR: "+chinese);
}
var sectionsPrefs=Preferences.Load();
var sectionA=new LibrarySection {Name="考试复习"};var sectionB=new LibrarySection {Name="专题学习"};
sectionsPrefs.Sections.AddRange([sectionA,sectionB]);sectionsPrefs.Topics.Add("分区测试主题");sectionsPrefs.Save();
var sectionRecord=new Course {Title="分区独立录音",Note="保留的笔记"};sectionRecord.Parts.Add(new AudioPart {File="retained.wav",Text="保留转写",Done=true});store.Save(sectionRecord);
var topicRecord=new Course {Title="主题录音",Topic="分区测试主题",Note="主题笔记"};store.Save(topicRecord);
LibrarySections.MoveRecord(store,sectionRecord,sectionA.Id);
LibrarySections.MoveTopic(sectionsPrefs,"分区测试主题",sectionA.Id);
var freshPrefs=Preferences.Load();var freshRecords=new Store().All();
Check(freshPrefs.Sections.Any(s=>s.Name=="考试复习")&&LibrarySections.SectionOf(freshPrefs,freshRecords.Single(c=>c.Id==sectionRecord.Id))==sectionA.Id&&LibrarySections.SectionOf(freshPrefs,freshRecords.Single(c=>c.Id==topicRecord.Id))==sectionA.Id,"独立录音和整个主题移至同级分区并在重启后恢复");
sectionA.Name="复习资料";sectionsPrefs.Save();
Check(Preferences.Load().Sections.Single(s=>s.Id==sectionA.Id).Name=="复习资料"&&LibrarySections.SectionOf(sectionsPrefs,topicRecord)==sectionA.Id,"重命名分区不改变主题与录音归属");
LibrarySections.MoveRecord(store,topicRecord,sectionB.Id);
Check(new Store().All().Single(c=>c.Id==topicRecord.Id).Topic==""&&LibrarySections.TopicSection(sectionsPrefs,"分区测试主题")==sectionA.Id,"单独移动主题内录音不移动整个主题");
sectionRecord.Archived=true;sectionRecord.IsRead=true;store.Save(sectionRecord);
Check(new Store().All().Single(c=>c.Id==sectionRecord.Id).Archived&&new Store().All().Single(c=>c.Id==sectionRecord.Id).Note=="保留的笔记","归档状态持久化且保留笔记转写");
sectionRecord.Archived=false;store.Save(sectionRecord);
var priorCount=store.All().Count;LibrarySections.Remove(store,sectionsPrefs,sectionA.Id);
var retained=store.All().Single(c=>c.Id==sectionRecord.Id);
Check(store.All().Count==priorCount&&retained.SectionId==""&&retained.Note=="保留的笔记"&&retained.Parts.Single().Text=="保留转写"&&LibrarySections.TopicSection(Preferences.Load(),"分区测试主题")=="","移除分区将内容移回默认区域且不删除音频记录或笔记");
Check(JsonSerializer.Deserialize<Course>("{\"Title\":\"旧记录\"}") is {SectionId:"",Archived:false},"旧版本记录兼容新增分区字段");
var deleteSection=new LibrarySection {Name="删除范围测试"};sectionsPrefs.Sections.Add(deleteSection);sectionsPrefs.Save();
LibrarySections.MoveTopic(sectionsPrefs,"分区测试主题",deleteSection.Id);
var directDelete=new Course {Title="分区独立录音",SectionId=deleteSection.Id};
var nestedDelete=new Course {Title="分区主题录音",Topic="分区测试主题"};
foreach(var testCourse in new[]{directDelete,nestedDelete}) {Directory.CreateDirectory(testCourse.Folder);File.WriteAllText(Path.Combine(testCourse.Folder,"part.wav"),"test");store.Save(testCourse);}
var keepCount=store.All().Count-2;
LibrarySections.DeleteRecordings(store,sectionsPrefs,deleteSection.Id);
Check(store.All().Count==keepCount&&store.All().Any(c=>c.Id==sectionRecord.Id)&&!Directory.Exists(directDelete.Folder)&&!Directory.Exists(nestedDelete.Folder)&&Preferences.Load().Sections.Any(s=>s.Id==deleteSection.Id)&&Preferences.Load().Topics.Contains("分区测试主题"),"删除分区录音覆盖独立录音和主题内录音，保留分区主题及其他分区内容");
new Store().Save(directDelete);new Store().Save(nestedDelete);
Check(!new Store().All().Any(c=>c.Id==directDelete.Id||c.Id==nestedDelete.Id),"删除分区录音后旧回调不能复活记录");
var modelBytes=new byte[1024];BitConverter.GetBytes(0x67676d6c).CopyTo(modelBytes,0);
var modelHash=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(modelBytes));
var modelTarget=Path.Combine(testRoot,"downloaded-model.bin");var modelProgress=new RecordingProgress();
using(var client=new HttpClient(new ModelResponseHandler(modelBytes)))await ModelDownloader.Download(client,new Uri("https://model.test/model"),modelTarget,modelHash,1024,modelProgress,CancellationToken.None);
Check(File.ReadAllBytes(modelTarget).SequenceEqual(modelBytes)&&!File.Exists(modelTarget+".download")&&modelProgress.Messages.Any(m=>m.Contains("100%")),"模型流式下载完成并校验后才就绪，进度可显示");
File.WriteAllText(modelTarget,"existing-model");
using(var client=new HttpClient(new ModelResponseHandler(modelBytes))) {try {await ModelDownloader.Download(client,new Uri("https://model.test/model"),modelTarget,new string('0',64),1024,modelProgress,CancellationToken.None);throw new Exception("Bad hash accepted");}catch(IOException){}}
Check(File.ReadAllText(modelTarget)=="existing-model"&&!File.Exists(modelTarget+".download"),"模型校验失败删除临时文件且保留已有模型");
using(var client=new HttpClient(new ModelResponseHandler(modelBytes,1))) {try {await ModelDownloader.Download(client,new Uri("https://model.test/model"),modelTarget,modelHash,1024,modelProgress,CancellationToken.None);throw new Exception("Partial download accepted");}catch(IOException){}}
Check(File.ReadAllText(modelTarget)=="existing-model"&&!File.Exists(modelTarget+".download"),"不完整模型不会替换已有模型");
using(var client=new HttpClient(new ModelResponseHandler(modelBytes)))using(var cancelled=new CancellationTokenSource()){cancelled.Cancel();try {await ModelDownloader.Download(client,new Uri("https://model.test/model"),modelTarget,modelHash,1024,modelProgress,cancelled.Token);throw new Exception("Cancellation ignored");}catch(OperationCanceledException){}}
Check(File.ReadAllText(modelTarget)=="existing-model"&&!File.Exists(modelTarget+".download"),"取消下载保留已有模型并清理临时文件");
await UpdateChecks.Run(testRoot,Check);
await MirrorAndBalanceChecks.Run(testRoot,Check);
RunStreamingAsrChecks();
File.WriteAllText(Path.Combine(testRoot,"results.json"),JsonSerializer.Serialize(results,new JsonSerializerOptions {WriteIndented=true})); Console.WriteLine("Results: "+testRoot);

static void RunStreamingAsrChecks()
{
    var root = Path.Combine(AppContext.BaseDirectory, "streaming-asr-test", Guid.NewGuid().ToString("N"));
    Environment.SetEnvironmentVariable("LINGNOTE_DATA", root);
    Paths.Init();
    void Verify(bool condition, string name) { if (!condition) throw new Exception("FAIL: " + name); Console.WriteLine("PASS: " + name); }

    var vad = new AdaptiveSpeechVad(startConfirmMs: 60, endSilenceMs: 200);
    var silence = new float[AdaptiveSpeechVad.FrameSamples];
    var tone = Enumerable.Range(0, AdaptiveSpeechVad.FrameSamples).Select(i => 0.15f * MathF.Sin(2 * MathF.PI * 440 * i / 16000f)).ToArray();
    bool sawStart = false, sawEnd = false;
    for (int i = 0; i < 6; i++) { var d = vad.ProcessFrame(tone); sawStart |= d.SpeechStarted; }
    for (int i = 0; i < 15; i++) { var d = vad.ProcessFrame(silence); sawEnd |= d.SpeechEnded; }
    Verify(sawStart && sawEnd, "自适应 VAD 正确检测语音起止端点");

    var wav = Pcm16Converter.EncodeWav16kMono(tone);
    Verify(wav.Length == 44 + tone.Length * 2 && Encoding.ASCII.GetString(wav, 0, 4) == "RIFF", "PCM16 WAV 编码头与长度正确");

    var dgUri = DeepgramStreamingBackend.BuildUri("", "nova-3", "zh", ["TCP", "CSMA/CD"]);
    Verify(dgUri.AbsoluteUri.Contains("model=nova-3") && dgUri.AbsoluteUri.Contains("language=zh-CN") && dgUri.AbsoluteUri.Contains("keyterm=TCP"), "Deepgram 流式 URI 包含语言与术语热词");
    var dgInterim = DeepgramStreamingBackend.ParseMessage("""{"type":"Results","start":1.5,"is_final":false,"channel":{"alternatives":[{"transcript":"hello world"}]}}""", 0, "en");
    var dgFinal = DeepgramStreamingBackend.ParseMessage("""{"type":"Results","start":2.0,"is_final":true,"channel":{"alternatives":[{"transcript":"測試字幕"}]}}""", 0, "zh");
    Verify(dgInterim?.Draft?.Text == "hello world" && dgFinal?.Final.Single().Text == "测试字幕", "Deepgram 流式草稿/定稿解析及简中归一化正确");

    var (_, dsInterim, _) = DashScopeStreamingBackend.ParseMessage("""{"header":{"event":"result-generated"},"payload":{"output":{"sentence":{"begin_time":1200,"text":"正在说","sentence_end":false}}}}""", 0, "zh");
    var (_, dsFinal, _) = DashScopeStreamingBackend.ParseMessage("""{"header":{"event":"result-generated"},"payload":{"output":{"sentence":{"begin_time":1200,"text":"說完了","sentence_end":true}}}}""", 0, "zh");
    Verify(dsInterim?.Draft?.Text == "正在说" && dsFinal?.Final.Single().Text == "说完了" && Math.Abs(dsFinal.Final.Single().Seconds - 1.2) < 0.01, "阿里云百炼流式草稿/定稿与毫秒时间戳解析正确");

    var gummyPayload = DashScopeStreamingBackend.BuildRunTaskJson("t1", "gummy-realtime-v1", "auto", "zh", true);
    Verify(gummyPayload.Contains("gummy-realtime-v1") && gummyPayload.Contains("translation_enabled") && gummyPayload.Contains("\"zh\""), "百炼 Gummy 二合一启动指令包含实时翻译参数");
    var (_, gummyFinal, _) = DashScopeStreamingBackend.ParseMessage("""{"header":{"event":"result-generated"},"payload":{"output":{"transcription":{"begin_time":800,"text":"Hello world","sentence_end":true},"translations":[{"lang":"zh","text":"你好，世界","sentence_end":true}]}}}""", 0, "en", "zh");
    Verify(gummyFinal?.Final.Single().Text == "Hello world" && gummyFinal.Final.Single().Translation == "你好，世界", "百炼 Gummy 二合一原生同步双语解析正确");
    Verify(RecognitionLanguages.LiveSources[0].Code == "auto" && RecognitionLanguages.UsesCaptionAi("zh", "en"), "源语言首位支持自动检测且中译英可触发翻译");
    Verify(MainWindow.IsOverlappingCaption("在本视频中，我将向你展示你可以在十个不同的BU上运行的最佳本地AI模型。", "在这个视频中，我要向你展示你能在十个不同预算下运行的最佳本地AI模型。我们将从一台旧电脑开始。") && !MainWindow.IsOverlappingCaption("今天讲物理层", "明天讲传输层"), "重叠/修订重复字幕自动合并去重逻辑正确");

    Verify(OpenAiCompatibleStreamingBackend.ResolveEndpoint("http://127.0.0.1:8000/v1").AbsolutePath == "/v1/audio/transcriptions", "OpenAI 兼容自托管语音端点拼接正确");
    Verify(OpenAiCompatibleStreamingBackend.BuildPrompt(["Qwen3-ASR", "WASAPI"], ["上一段话"]).Contains("Qwen3-ASR"), "OpenAI 兼容识别提示词包含术语表");

    var p = new Preferences { AsrProvider = "dashscope", AsrModel = "paraformer-realtime-v2", CaptionGlossary = "TCP, CSMA/CD\n信道", GenerationMode = "meeting", CaptionTranslationMode = "local_nmt", CaptionTranslationBaseUrl = "http://127.0.0.1:8080/v1", CaptionTranslationModel = "qwen-mt-turbo" };
    p.SetAsrKey("ds-secret-key");
    p.SaveApi();
    new Preferences().Save();
    var reloaded = Preferences.Load();
    Verify(reloaded.AsrProvider == "dashscope" && reloaded.GetAsrKey() == "ds-secret-key" && reloaded.GlossaryTerms().Length == 3 && reloaded.GenerationMode == "meeting" && reloaded.CaptionTranslationMode == "local_nmt" && reloaded.CaptionTranslationBaseUrl == "http://127.0.0.1:8080/v1" && reloaded.CaptionTranslationModel == "qwen-mt-turbo", "实时语音、本地翻译模式、加密 Key、术语表与会议纪要模式持久化");
    Verify(NotePrompts.MeetingRules.Contains("## 行动项（To-Do）") && NotePrompts.MeetingSegment("周会", 1, 1, "转写", ["OKR"]).Contains("OKR"), "AI 会议纪要模板包含议题/结论/待办与术语表");
    Verify(StreamingAsrRouter.IsReady(reloaded, out _), "已配置云端 API Key 时流式语音引擎状态就绪");

    // Test 0-VRAM local translation model pair discovery + persistent stdio IPC
    var pairSrc = Path.Combine(root, "import-src", "en-zh");
    Directory.CreateDirectory(pairSrc);
    File.WriteAllText(Path.Combine(pairSrc, "config.yml"), "models:\n  - model.intgemm.alphas.bin\n");
    LocalTranslationModels.ImportPair(pairSrc);
    Verify(LocalTranslationModels.FindPair("en", "zh") != null && LocalTranslationModels.FindPair("auto", "zh") != null, "本地 0 显存 Bergamot 翻译语对导入与自动匹配正确");
    using (var mockLocal = new BergamotProcessTranslator("powershell.exe", ["-NoProfile", "-Command", "[Console]::InputEncoding=[Text.Encoding]::UTF8;[Console]::OutputEncoding=[Text.Encoding]::UTF8;while($null -ne ($l=[Console]::In.ReadLine())){[Console]::Out.WriteLine('測試譯文:'+$l)}"], "zh"))
    {
        var out1 = mockLocal.TranslateAsync("Hello", CancellationToken.None).GetAwaiter().GetResult();
        var out2 = mockLocal.TranslateAsync("World", CancellationToken.None).GetAwaiter().GetResult();
        Verify(out1 == "测试译文:Hello" && out2 == "测试译文:World", "本地 0 显存翻译常驻进程 IPC 复用与简中归一化正常");
    }

    // Test real in-process BergamotTranslatorSharp (0 VRAM, pure CPU) on installed en-zh and zh-en packs
    var repoEnZh = Path.Combine(Paths.ProjectDirectory, "Data", "models", "local-translate", "en-zh");
    var repoZhEn = Path.Combine(Paths.ProjectDirectory, "Data", "models", "local-translate", "zh-en");
    if (Directory.Exists(repoEnZh) && File.Exists(Path.Combine(repoEnZh, "model.enzh.intgemm.alphas.bin")))
    {
        using var enZh = new NativeBergamotTranslator(Path.Combine(repoEnZh, "config.yml"), "zh");
        var sw = Stopwatch.StartNew();
        var zhOut = enZh.TranslateAsync("In this video, I will show you the best local AI models you can run on ten different budgets.", CancellationToken.None).GetAwaiter().GetResult();
        sw.Stop();
        Verify(!string.IsNullOrWhiteSpace(zhOut) && zhOut.Any(c => c >= 0x4E00 && c <= 0x9FFF), $"本地 0 显存 Bergamot 英→中实测成功（{sw.ElapsedMilliseconds}ms）：{zhOut}");
    }
    if (Directory.Exists(repoZhEn) && File.Exists(Path.Combine(repoZhEn, "model.zhen.intgemm.alphas.bin")))
    {
        using var zhEn = new NativeBergamotTranslator(Path.Combine(repoZhEn, "config.yml"), "en");
        var sw = Stopwatch.StartNew();
        var enOut = zhEn.TranslateAsync("计算机网络由若干节点和连接这些节点的链路组成。", CancellationToken.None).GetAwaiter().GetResult();
        sw.Stop();
        Verify(!string.IsNullOrWhiteSpace(enOut) && enOut.Contains("network", StringComparison.OrdinalIgnoreCase), $"本地 0 显存 Bergamot 中→英实测成功（{sw.ElapsedMilliseconds}ms）：{enOut}");
    }
    // Test real Sherpa-ONNX local streaming + Pass 2 SenseVoice + Silero VAD inference
    var repoStreaming = Path.Combine(Paths.ProjectDirectory, "Data", "models", "sherpa-onnx", "streaming");
    var repoSenseVoice = Path.Combine(Paths.ProjectDirectory, "Data", "models", "sherpa-onnx", "sense-voice");
    var repoVad = Path.Combine(Paths.ProjectDirectory, "Data", "models", "sherpa-onnx", "vad", "silero_vad.onnx");
    if (Directory.Exists(repoStreaming))
    {
        SherpaOnnxModels.ImportFolder(repoStreaming, isSenseVoice: false);
        if (File.Exists(repoVad)) SherpaOnnxModels.ImportSileroVadFile(repoVad);
        if (Directory.Exists(repoSenseVoice)) SherpaOnnxModels.ImportFolder(repoSenseVoice, isSenseVoice: true);
        Verify(SherpaOnnxModels.StreamingAvailable && Transcriber.ModelAvailable, "Sherpa-ONNX 本地流式模型导入并就绪");
        using var localAsr = new Transcriber();
        var zhWav = Path.Combine(Paths.ProjectDirectory, "assets", "chinese-lesson.wav");
        var zhText = localAsr.Run(new AudioPart { File = zhWav }, CancellationToken.None, language: "zh").GetAwaiter().GetResult();
        Verify(!string.IsNullOrWhiteSpace(zhText) && zhText.Contains("网络"), "Sherpa-ONNX 本地识别真实中文课程音频成功：" + zhText);
        if (SherpaOnnxModels.SenseVoiceAvailable && SherpaOnnxModels.SileroVadAvailable)
        {
            var enWav = Path.Combine(Paths.ProjectDirectory, "assets", "jfk.wav");
            var enText = localAsr.Run(new AudioPart { File = enWav }, CancellationToken.None, language: "en").GetAwaiter().GetResult();
            Verify(!string.IsNullOrWhiteSpace(enText) && enText.Contains("country", StringComparison.OrdinalIgnoreCase), "SenseVoice + Silero VAD 真实英语识别（带标点/大小写）成功：" + enText);
        }
    }
    // Test SmoothCaptionRevealer relaxed speech-rate pacing, lossless full translation, and monotonic anti-rollback guard
    Verify(SherpaTwoPassStreamingBackend.NormalizeAllCapsEnglish("IN THIS VIDEO I'LL SHOW YOU") == "In this video I'll show you", "流式 Pass 1 全大写英文自动归一化为自然大小写");
    double fakeClock = 0.0;
    var revealer = new SmoothCaptionRevealer(() => fakeClock);
    Verify(revealer.SetTarget("正在聆听…", immediate: true) && revealer.Displayed == "正在聆听…" && !revealer.IsPending, "占位提示语立即显示不走打字机");

    // Utterance 1 arrives: starts with first char, reveals calmly at ~375ms/char
    revealer.SetTarget("在此视频中", utteranceId: 2.0);
    Verify(revealer.Displayed == "在" && revealer.IsPending, "首句启动出首字且无空白帧");
    fakeClock += 0.37;
    revealer.Advance(0.37);
    Verify(revealer.Displayed == "在此", $"按舒缓跟读语速 ~375ms/字平稳推进到第 2 字（实际：{revealer.Displayed}）");

    // Context refines translation: preserves full accurate translation without garbled stitching or restarting from char 0
    revealer.SetTarget("在这个视频里，我将向您展示", utteranceId: 2.0);
    Verify(revealer.Displayed == "在这" && revealer.Target == "在这个视频里，我将向您展示", $"上下文修订译文时保持完整准确译文且不从头重打（实际：{revealer.Displayed} / {revealer.Target}）");

    int steps = 0;
    while (revealer.IsPending && steps++ < 50) { fakeClock += 0.30; revealer.Advance(0.30); }
    Verify(revealer.Displayed == "在这个视频里，我将向您展示" && steps is >= 8 and <= 24, $"整句跟随舒缓语速匀速流淌完毕（共 {steps} 拍）");

    // Utterance 2 arrives 0.4s after Utterance 1 finished: holds Utterance 1 for reading before switching!
    fakeClock += 0.40;
    revealer.SetTarget("计算机网络由若干节点组成。", utteranceId: 6.5);
    Verify(revealer.Displayed == "在这个视频里，我将向您展示" && revealer.IsPending, "上一段刚吐完时新段先排队停留，不生硬抢切");
    // Stale older utterance update arrives out-of-order: MUST be ignored (no rollback flash!)
    Verify(!revealer.SetTarget("在这个视频里，我将向您展示", utteranceId: 2.0) && revealer.Displayed == "在这个视频里，我将向您展示", "过期旧句回调被单调锁拦截，绝不倒退闪回");
    // Advance past the 1.25s hold window: now gracefully transitions to Utterance 2!
    fakeClock += 0.90;
    Verify(revealer.Advance(0.90) && revealer.SwitchedOnLastStep && revealer.Displayed == "计", "停留期满后从容切换到下一段并从首字开始生长");
    while (revealer.IsPending) { fakeClock += 0.32; revealer.Advance(0.32); }
    Verify(revealer.Displayed == "计算机网络由若干节点组成。", "句尾标点随末字自然连带落位不卡顿");

    // Test Phase 1 Scene-Driven Studio: multi-scene templates, timestamp parser & prompt citations
    Verify(SceneTemplates.All.Length == 5 && SceneTemplates.Get("lecture").Name == "学术讲座" && SceneTemplates.Get("interview").Name == "访谈沟通", "多场景整理模板包含网课/会议/讲座/访谈/自定义");
    Verify(SceneTemplates.TryParseTimestamp("04:18", out var sec1) && sec1 == 258 && SceneTemplates.TryParseTimestamp("01:02:05", out var sec2) && sec2 == 3725, "时间锚点 [mm:ss] 与 [hh:mm:ss] 解析准确");
    var (lecturePrompt, _) = SceneTemplates.ResolvePrompt("lecture", null);
    var (customPrompt, _) = SceneTemplates.ResolvePrompt("custom", "请输出三点总结");
    Verify(lecturePrompt.Contains("核心论点") && lecturePrompt.Contains("[04:18]") && customPrompt.Contains("请输出三点总结"), "讲座与自定义场景提示词包含结构与时间锚点规则");
    var sampleCourse = new Course { Title = "融合测试", QuickNotes = "[02:10] 重点关注 TCP 拥塞控制", Screenshots = [new CourseScreenshot(130, @"C:\shots\tcp_cwnd.png")] };
    string supplements = SceneTemplates.BuildUserSupplements(sampleCourse);
    Verify(supplements.Contains("<用户随手记>") && supplements.Contains("TCP 拥塞控制") && supplements.Contains("[02:10] tcp_cwnd.png"), "随手记与录音截屏时间点正确融合进 AI 整理提示词");

    // Test Phase 3: MindMap parser/Mermaid exporter & automatic Glossary discovery
    string sampleMd = "## 模型量化\n- FP16 占 2 字节 [01:20]\n- INT4 本地常用\n## 术语与人名表\n| 术语 | 含义 |\n| --- | --- |\n| VRAM | 显存 |\n| Bergamot | 本地离线翻译引擎 |";
    var mindTree = MindMapView.ParseMarkdown("本地大模型", sampleMd);
    string mermaid = MindMapView.ToMermaid(mindTree);
    Verify(mindTree.Children.Count == 2 && mermaid.Contains("mindmap") && mermaid.Contains("模型量化"), "思维导图解析 Markdown 层级并生成标准 Mermaid 导图源码");
    var newTerms = GlossaryExtractor.DiscoverNewTerms(sampleMd, ["FP16"]);
    Verify(newTerms.Contains("VRAM") && newTerms.Contains("Bergamot") && !newTerms.Contains("FP16"), "术语自动发现过滤已有术语并提取新专有名词");

    // Test dual-source audio mixer (system loopback 48kHz stereo float + mic 16kHz mono PCM16)
    Verify(AudioInputModes.Normalize("mic") == AudioInputModes.Mic
        && AudioInputModes.Normalize("system") == AudioInputModes.System
        && AudioInputModes.Normalize("unknown") == AudioInputModes.Both
        && AudioInputModes.ShortLabel("both") == "系统 + 麦克风", "音源模式规范化与显示标签正确");

    var mixer = new AudioStreamMixer();
    int sysCh = mixer.AddChannel(WaveFormat.CreateIeeeFloatWaveFormat(48000, 2));
    int micCh = mixer.AddChannel(new WaveFormat(16000, 16, 1));

    // Push 100ms of 16kHz mono PCM16 mic audio (1600 samples) while system loopback is silent
    var micPcm16 = new byte[1600 * 2];
    for (int i = 0; i < 1600; i++)
    {
        short sample = (short)(Math.Sin(2 * Math.PI * 440.0 * i / 16000.0) * 16000);
        micPcm16[i * 2] = (byte)(sample & 0xFF);
        micPcm16[i * 2 + 1] = (byte)((sample >> 8) & 0xFF);
    }
    mixer.Push(micCh, micPcm16, 0, micPcm16.Length);
    var (micOnlyBytes, micOnlyCount, micOnlyPeak) = mixer.MixFrames(2400); // 50ms at 48kHz
    Verify(micOnlyCount == 2400 * 2 * 4 && micOnlyPeak > 0.25f && micOnlyPeak < 0.7f, "系统静音时单路 16kHz 麦克风重采样并正常输出");

    // Push both loud system (0.8) and loud mic (0.8) simultaneously -> SoftClip keeps peak <= 1.0
    var loudSys = new float[480 * 2];
    Array.Fill(loudSys, 0.8f);
    var loudSysBytes = new byte[loudSys.Length * 4];
    Buffer.BlockCopy(loudSys, 0, loudSysBytes, 0, loudSysBytes.Length);
    var loudMic = new byte[160 * 2];
    for (int i = 0; i < 160; i++) { short s = 26000; loudMic[i * 2] = (byte)(s & 0xFF); loudMic[i * 2 + 1] = (byte)((s >> 8) & 0xFF); }
    mixer.Push(sysCh, loudSysBytes, 0, loudSysBytes.Length);
    mixer.Push(micCh, loudMic, 0, loudMic.Length);
    var (_, _, mixedPeak) = mixer.MixFrames(480);
    Verify(mixedPeak > 0.95f && mixedPeak <= 1.0f && MathF.Abs(AudioStreamMixer.SoftClip(0.5f) - 0.5f) < 1e-6f, "双路高音量叠加触发软削波防破音，正常音量保持无损");

    // Overflow cap: pushing 1 second of audio without draining caps buffer at <= 500ms (24000 frames)
    var oneSecSys = new byte[48000 * 2 * 4];
    mixer.Push(sysCh, oneSecSys, 0, oneSecSys.Length);
    Verify(mixer.BufferedFrames(sysCh) <= 24000, "混音器缓冲区自动裁剪溢出，防止长时间录音延迟累积");

    // Test MicVoiceConditioner: removes DC offset, boosts quiet speech, leaves silence noise unboosted
    var cond = new MicVoiceConditioner(48000, 2);
    var dcBlock = new float[4800 * 2];
    Array.Fill(dcBlock, 0.35f);
    for (int b = 0; b < 5; b++) cond.Process(dcBlock, dcBlock.Length);
    Verify(MathF.Abs(dcBlock[^1]) < 0.02f, "麦克风高通滤波有效消除直流偏置与低频底噪");

    var condSpeech = new MicVoiceConditioner(48000, 2);
    double quietOutRms = 0;
    for (int b = 0; b < 30; b++)
    {
        var block = new float[960 * 2]; // 20ms of quiet 500 Hz speech-band tone (amp 0.025 -> rms ~0.0177)
        for (int f = 0; f < 960; f++)
        {
            float v = 0.025f * MathF.Sin(2f * MathF.PI * 500f * (b * 960 + f) / 48000f);
            block[f * 2] = v; block[f * 2 + 1] = v;
        }
        condSpeech.Process(block, block.Length);
        if (b == 29) quietOutRms = Math.Sqrt(block.Average(x => (double)x * x));
    }
    Verify(quietOutRms > 0.04 && quietOutRms < 0.20, $"外部麦克风偏小声自动增益提升至清晰识别区间（RMS={quietOutRms:F3}）");

    var condNoise = new MicVoiceConditioner(48000, 2);
    double noiseOutRms = 0;
    for (int b = 0; b < 20; b++)
    {
        var block = new float[960 * 2];
        for (int f = 0; f < 960; f++)
        {
            float v = 0.0006f * MathF.Sin(2f * MathF.PI * 1000f * (b * 960 + f) / 48000f);
            block[f * 2] = v; block[f * 2 + 1] = v;
        }
        condNoise.Process(block, block.Length);
        if (b == 19) noiseOutRms = Math.Sqrt(block.Average(x => (double)x * x));
    }
    Verify(noiseOutRms >= 0.00035 && noiseOutRms < 0.001, $"静音底噪不被放大且轻声辅音绝不被压静音（RMS={noiseOutRms:F5}）");

    // Test scene-aware SpeechEndpointProfile & semantic anti-split logic
    var meetingMic = SpeechEndpointProfile.Resolve("meeting", AudioInputModes.Mic);
    var classroomMic = SpeechEndpointProfile.Resolve("classroom", AudioInputModes.Mic);
    var lectureMic = SpeechEndpointProfile.Resolve("lecture", AudioInputModes.Mic);
    var classroomSys = SpeechEndpointProfile.Resolve("classroom", AudioInputModes.System);
    Verify(meetingMic.EndSilenceMs < classroomMic.EndSilenceMs
        && classroomMic.EndSilenceMs < lectureMic.EndSilenceMs
        && classroomSys.EndSilenceMs < classroomMic.EndSilenceMs,
        $"场景化断句时长符合真实语境（会议 {meetingMic.EndSilenceMs}ms < 网课 {classroomMic.EndSilenceMs}ms < 讲座 {lectureMic.EndSilenceMs}ms）");
    Verify(SpeechEndpointProfile.LooksIncomplete("我觉得这个方案但是")
        && SpeechEndpointProfile.LooksIncomplete("第一点，")
        && SpeechEndpointProfile.LooksIncomplete("We should check because")
        && !SpeechEndpointProfile.LooksIncomplete("这个方案已经验证通过。"),
        "未完句语义检测准确识别连接词/逗号/完整句末标点");

    var dgLectureUri = DeepgramStreamingBackend.BuildUri("", "nova-3", "zh", [], lectureMic).ToString();
    Verify(dgLectureUri.Contains($"endpointing={lectureMic.DeepgramEndpointingMs}")
        && dgLectureUri.Contains($"utterance_end_ms={lectureMic.DeepgramUtteranceEndMs}"),
        "Deepgram 流式 URI 按场景动态下发断句时长");

    string dashParaformer = DashScopeStreamingBackend.BuildRunTaskJson("t1", "paraformer-realtime-v2", "zh", null, false, classroomMic);
    Verify(dashParaformer.Contains("\"semantic_punctuation_enabled\":false")
        && dashParaformer.Contains($"\"max_sentence_silence\":{classroomMic.DashScopeMaxSilenceMs}"),
        "百炼 Paraformer 开启低延迟流式 VAD 模式并下发场景化静音阈值");
    Verify(NativeBergamotTranslator.CleanNmtOutput("Hello ,   world .", "en") == "Hello, world.",
        "本地翻译输出自动清理多余空格与标点前空格");

    Verify(MainWindow.TryStitchSplitCaption("我觉得这个方案", "还可以继续优化。", 0.6, 1.3) == "我觉得这个方案还可以继续优化。"
        && MainWindow.TryStitchSplitCaption("这句话已经说完了。", "这是下一句。", 0.5, 1.3) == null
        && MainWindow.TryStitchSplitCaption("We can improve", "latency further.", 0.5, 1.3) == "We can improve latency further.",
        "防误切续句仅在无句末标点且短停顿内无缝拼接");

    // Test stateful StreamingMono16kResampler
    var streamResampler = new StreamingMono16kResampler();
    var stereo48k = new byte[4800 * 2 * 4]; // 100ms at 48kHz stereo float
    var r1 = streamResampler.Process(AudioStreamMixer.OutputFormat, stereo48k, 0, stereo48k.Length);
    var r2 = streamResampler.Process(AudioStreamMixer.OutputFormat, stereo48k, 0, stereo48k.Length);
    Verify(r1.Length + r2.Length >= 3000 && r1.Length + r2.Length <= 3300, "有状态流式 48k→16k 重采样连续稳定输出");

    // Test long Chinese text chunking for Bergamot NMT (prevents silent truncation on long speeches)
    string longZh = "今天我们重点讨论计算机网络中的传输层协议，包括面向连接的可靠传输控制协议，以及无连接的用户数据报协议，此外还会分析滑动窗口和拥塞控制机制，最后通过实际抓包案例总结排查网络延迟的完整步骤。";
    var nmtChunks = NativeBergamotTranslator.SplitForNmt(longZh);
    Verify(nmtChunks.Count >= 2 && string.Concat(nmtChunks) == longZh && nmtChunks.All(c => c.Length <= 48),
        $"长中文口语按语义分块送入本地翻译无一字遗漏（分 {nmtChunks.Count} 段）");

    // Regression guards: never silently hijack paraformer-realtime-v2 to gummy, never leak cross-provider API keys
    var paraformerCrossLang = new DashScopeStreamingBackend("", "paraformer-realtime-v2", "sk-test", "zh", "en", []);
    Verify(!paraformerCrossLang.ProvidesNativeTranslation && paraformerCrossLang.DisplayName == "阿里云百炼流式",
        "百炼 Paraformer 在跨语言场景下绝不被静默替换为 Gummy");
    var crossPrefs = new Preferences
    {
        BaseUrl = "https://api.deepseek.com/v1",
        CaptionTranslationBaseUrl = "https://api.openai.com/v1"
    };
    crossPrefs.SetKey("sk-deepseek-only");
    crossPrefs.SetAsrKey("sk-bailian-only");
    Verify(StreamingAsrRouter.ResolveTranslationEncryptedKey(crossPrefs, "https://api.openai.com/v1") == "",
        "不同服务商域名之间绝不误传其他平台的 API Key");
    Verify(StreamingAsrRouter.ResolveTranslationEncryptedKey(crossPrefs, "https://dashscope.aliyuncs.com/compatible-mode/v1") == crossPrefs.AsrEncryptedKey,
        "百炼翻译地址在独立 Key 留空时正确复用百炼识别 Key");
    crossPrefs.SetCaptionTranslationKey("sk-dedicated-trans");
    Verify(StreamingAsrRouter.ResolveTranslationEncryptedKey(crossPrefs, "https://api.openai.com/v1") == crossPrefs.CaptionTranslationEncryptedKey,
        "独立填写的翻译 API Key 始终最高优先级生效");
}


sealed class RejectingProxy : IWebProxy
{
    public System.Net.ICredentials? Credentials {get;set;}
    public bool IsBypassed(Uri host)=>false;
    public Uri GetProxy(Uri destination)=>throw new InvalidOperationException("请求不应访问系统代理");
}
sealed class RecordingProgress : IProgress<string>
{
    public List<string> Messages {get;}=[];
    public void Report(string value)=>Messages.Add(value);
}
sealed class ModelResponseHandler(byte[] bytes,int extraLength=0) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var response=new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(bytes)};
        response.Content.Headers.ContentLength=bytes.Length+extraLength;
        return Task.FromResult(response);
    }
}
