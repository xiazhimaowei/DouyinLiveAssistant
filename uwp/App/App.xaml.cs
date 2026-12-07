using System;
using System.Threading.Tasks;
using Windows.ApplicationModel;
using Windows.ApplicationModel.Activation;
using Windows.ApplicationModel.AppService;
using Windows.ApplicationModel.Background;
using Windows.Data.Json;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace DouyinAssistant
{
    /// <summary>
    /// 应用入口：
    ///  - 启动时拉起 FullTrust Agent（CDP 引擎所在进程）
    ///  - in-process AppService：Agent 连回来后双向通信（Windows.Data.Json，无第三方依赖）
    /// </summary>
    public sealed partial class App : Application
    {
        public static App Current { get; private set; }

        // Agent 连接建立后的通道（双向）
        private AppServiceConnection _agentConn;
        private BackgroundTaskDeferral _bgDeferral;

        public event Action<JsonObject> AgentEvent;   // Agent 推来的事件（log/status/...）
        public event Action AgentConnected;

        public App()
        {
            Current = this;
        }

        protected override void OnLaunched(LaunchActivatedEventArgs e)
        {
            Frame rootFrame = Window.Current.Content as Frame;
            if (rootFrame == null)
            {
                rootFrame = new Frame();
                Window.Current.Content = rootFrame;
            }
            if (rootFrame.Content == null)
            {
                rootFrame.Navigate(typeof(MainPage), e.Arguments);
            }
            Window.Current.Activate();

            // 拉起 FullTrust Agent
            _ = LaunchAgentAsync();
        }

        private async Task LaunchAgentAsync()
        {
            try
            {
                await FullTrustProcessLauncher.LaunchFullTrustProcessForCurrentAppAsync();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("Agent 启动失败: " + ex.Message);
            }
        }

        /// <summary>
        /// in-process AppService 入口：Agent 通过 AppServiceConnection 连进来时触发。
        /// </summary>
        protected override void OnBackgroundActivated(BackgroundActivatedEventArgs args)
        {
            base.OnBackgroundActivated(args);
            var details = args.TaskInstance.TriggerDetails as AppServiceTriggerDetails;
            if (details != null && details.CallerPackageFamilyName == Package.Current.Id.FamilyName)
            {
                _bgDeferral = args.TaskInstance.GetDeferral();
                _agentConn = details.AppServiceConnection;
                _agentConn.ServiceClosed += (_, __) =>
                {
                    try { _bgDeferral?.Complete(); } catch { }
                    _bgDeferral = null;
                    _agentConn = null;
                };
                _agentConn.RequestReceived += OnAgentMessage;
                AgentConnected?.Invoke();
            }
        }

        private async void OnAgentMessage(AppServiceConnection sender, AppServiceRequestReceivedEventArgs e)
        {
            var deferral = e.GetDeferral();
            try
            {
                var json = e.Request.Message != null ? e.Request.Message["json"] as string : null;
                if (!string.IsNullOrEmpty(json))
                {
                    JsonObject obj;
                    try { obj = JsonObject.Parse(json); }
                    catch { return; }

                    AgentEvent?.Invoke(obj);
                    // 保持 AppService 请求-响应配对
                    try
                    {
                        var ack = new Windows.Foundation.Collections.ValueSet();
                        ack["json"] = "{}";
                        await e.Request.SendResponseAsync(ack);
                    }
                    catch { }
                }
            }
            finally { deferral.Complete(); }
        }

        /// <summary>向 Agent 发指令并等待响应（8 秒超时，失败返回 null）。</summary>
        public async Task<JsonObject> SendToAgentAsync(JsonObject obj)
        {
            var conn = _agentConn;
            if (conn == null) return null;
            try
            {
                var vs = new Windows.Foundation.Collections.ValueSet();
                vs["json"] = obj.Stringify();
                var resp = await WithTimeout(conn.SendMessageAsync(vs).AsTask(), TimeSpan.FromSeconds(8));
                if (resp == null || resp.Message == null) return null;
                var json = resp.Message["json"] as string;
                return string.IsNullOrEmpty(json) ? null : JsonObject.Parse(json);
            }
            catch { return null; }
        }

        private static async Task<AppServiceResponse> WithTimeout(Task<AppServiceResponse> task, TimeSpan timeout)
        {
            var tcs = new TaskCompletionSource<AppServiceResponse>();
            var timer = Windows.System.Threading.ThreadPoolTimer.CreateTimer(_ => tcs.TrySetCanceled(), timeout);
            try
            {
                var done = await Task.WhenAny(task, tcs.Task);
                return done == task ? task.Result : null;
            }
            finally { timer.Cancel(); }
        }

        public bool AgentReady => _agentConn != null;
    }
}
