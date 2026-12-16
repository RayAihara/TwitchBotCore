using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TwitchBotCore
{
    public class TwitchBot : IDisposable
    {
        const string host = "irc.chat.twitch.tv";
        const int sslPort = 6697;
        const int plainPort = 6667;

        /// <summary>
        /// Twitchチャットの1メッセージあたりの最大文字数
        /// </summary>
        public const int MaxMessageLength = 500;

        /// <summary>
        /// この時間何も受信しなければ切断とみなす（Twitchは約5分ごとにPINGを送る）
        /// </summary>
        private static readonly TimeSpan readTimeout = TimeSpan.FromMinutes(6);

        /// <summary>
        /// 再接続待ち時間の上限
        /// </summary>
        private static readonly TimeSpan maxReconnectDelay = TimeSpan.FromSeconds(60);

        private readonly object stateLock = new object();
        private readonly SemaphoreSlim sendLock = new SemaphoreSlim(1, 1);
        private TaskCompletionSource<bool> connected = NewConnectedSource();
        private CancellationTokenSource cancellation;
        private Task runTask;
        private TcpClient tcpClient;
        private StreamReader streamReader;
        private StreamWriter streamWriter;
        private bool startMessageSent;
        private string loginFailureMessage;
        private bool disposedValue;

        /// <summary>
        /// botアカウントのID（ログイン名）
        /// </summary>
        public string ID { get; set; }

        /// <summary>
        /// botアカウントのアクセストークン
        /// "oauth:xxxx" 形式でも "xxxx" 形式でも可
        /// （chat:read と chat:edit スコープが必要）
        /// </summary>
        public string Oauth { get; set; }

        /// <summary>
        /// bot配置対象のチャンネルID
        /// </summary>
        public string TargetChannel { get; set; }

        /// <summary>
        /// bot起動時のメッセージ
        /// </summary>
        public string StartMessage { get; set; }

        /// <summary>
        /// botが起動中か否か
        /// </summary>
        public bool IsRunning { get; set; }

        /// <summary>
        /// Twitchのチャットサーバーに接続・ログイン済みか否か
        /// </summary>
        public bool IsConnected { get; private set; }

        /// <summary>
        /// TLS(SSL)で接続するか否か（既定: true）
        /// Twitchは暗号化接続(6697番ポート)を推奨しています
        /// </summary>
        public bool UseSsl { get; set; }

        /// <summary>
        /// 切断された場合に自動で再接続するか否か（既定: true）
        /// </summary>
        public bool AutoReconnect { get; set; }

        /// <summary>
        /// botを起動可能なステータスかどうか
        /// ID, Oauth, TargetChannelが空でないことを確認
        /// </summary>
        public bool IsCanEnable { get { return this.CheckBotProfile(); } }

        /// <summary>
        /// 対象チャンネルのチャットにメッセージが書き込まれた時に発生
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        public delegate void TwitchChatEventHandler(object sender, TwitchChatMessage e);

        /// <summary>
        /// 対象チャンネルのチャットにメッセージが書き込まれた時に発生
        /// </summary>
        public event TwitchChatEventHandler OnMessage = delegate { };

        /// <summary>
        /// チャットサーバーへのログインが完了した時に発生（再接続時も発生）
        /// </summary>
        public event EventHandler OnConnected = delegate { };

        /// <summary>
        /// チャットサーバーから切断された時に発生
        /// </summary>
        public event EventHandler OnDisconnected = delegate { };

        /// <summary>
        /// 認証失敗や通信エラーなどが発生した時に発生
        /// </summary>
        public event EventHandler<TwitchBotErrorEventArgs> OnError = delegate { };

        /// <summary>
        /// 書き込まれたチャットのステータス
        /// </summary>
        public class TwitchChatMessage : EventArgs
        {
            /// <summary>
            /// 送信者のログイン名（英数字）
            /// </summary>
            public string Sender { get; set; }

            /// <summary>
            /// メッセージ本文
            /// </summary>
            public string Message { get; set; }

            /// <summary>
            /// チャンネル名（#なし）
            /// </summary>
            public string Channel { get; set; }

            /// <summary>
            /// 送信者の表示名（日本語名など）。取得できない場合はSenderと同じ
            /// </summary>
            public string DisplayName { get; set; }

            /// <summary>
            /// 送信者のユーザーID
            /// </summary>
            public string UserId { get; set; }

            /// <summary>
            /// メッセージID
            /// </summary>
            public string MessageId { get; set; }

            /// <summary>
            /// /me で書き込まれたメッセージか否か
            /// </summary>
            public bool IsAction { get; set; }
        }

        /// <summary>
        /// コンストラクタ
        /// </summary>
        public TwitchBot() : this(string.Empty, string.Empty, string.Empty)
        {
        }

        /// <summary>
        /// コンストラクタ
        /// </summary>
        public TwitchBot(string id, string oauth) : this(id, oauth, string.Empty)
        {
        }

        /// <summary>
        /// コンストラクタ
        /// </summary>
        public TwitchBot(string id, string oauth, string targetChannel)
        {
            this.ID = id;
            this.Oauth = oauth;
            this.TargetChannel = targetChannel;
            this.StartMessage = "bot started.";
            this.IsRunning = false;
            this.UseSsl = true;
            this.AutoReconnect = true;
        }

        /// <summary>
        /// Botの起動
        /// </summary>
        public void Start()
        {
            lock (this.stateLock)
            {
                if (this.disposedValue)
                {
                    throw new ObjectDisposedException(nameof(TwitchBot));
                }

                if (this.runTask != null && !this.runTask.IsCompleted)
                {
                    return;
                }

                this.IsRunning = true;

                if (!this.CheckBotProfile())
                {
                    //以前と同様、設定が不足している場合は何もしない
                    return;
                }

                this.startMessageSent = false;
                this.loginFailureMessage = null;
                this.cancellation = new CancellationTokenSource();
                CancellationToken token = this.cancellation.Token;
                this.runTask = Task.Run(() => this.RunLoop(token));
            }
        }

        /// <summary>
        /// Botの停止
        /// 送信中のメッセージがあれば最大1秒待ってから切断します
        /// </summary>
        public void Stop()
        {
            CancellationTokenSource cts;

            lock (this.stateLock)
            {
                cts = this.cancellation;
                this.cancellation = null;
                this.IsRunning = false;
            }

            if (cts == null)
            {
                //未接続のまま待っている送信を解放する
                this.connected.TrySetResult(false);
                return;
            }

            //直前に送ったメッセージ(停止メッセージなど)の送信完了を少し待つ
            if (this.sendLock.Wait(TimeSpan.FromSeconds(1)))
            {
                this.sendLock.Release();
            }

            cts.Cancel();
            this.CloseConnection();
            this.connected.TrySetResult(false);
        }

        /// <summary>
        /// チャットへのメッセージ送信
        /// </summary>
        /// <param name="channel">対象チャンネルのID</param>
        /// <param name="message">送信メッセージ</param>
        /// <returns></returns>
        public async Task SendMessage(string channel, string message)
        {
            channel = NormalizeChannel(channel);
            message = SanitizeMessage(message);

            if (channel == string.Empty || message == string.Empty)
            {
                return;
            }

            await this.SendRawAsync($"PRIVMSG #{channel} :{message}", true).ConfigureAwait(false);
        }

        /// <summary>
        /// 対象チャンネルのチャットへのメッセージ送信
        /// </summary>
        /// <param name="message">送信メッセージ</param>
        /// <returns></returns>
        public async Task SendMessage(string message)
        {
            if (!string.IsNullOrEmpty(this.TargetChannel))
            {
                await this.SendMessage(this.TargetChannel, message).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// オブジェクトのクローンを生成します
        /// </summary>
        /// <returns></returns>
        public TwitchBot Clone()
        {
            TwitchBot result = new TwitchBot(this.ID, this.Oauth, this.TargetChannel);
            result.StartMessage = this.StartMessage;
            result.UseSsl = this.UseSsl;
            result.AutoReconnect = this.AutoReconnect;

            return result;
        }

        /// <summary>
        /// ID, Oauth, TargetChannelが空でないことを確認
        /// </summary>
        /// <returns>botを起動可能なステータスかどうか</returns>
        private bool CheckBotProfile()
        {
            bool result = true;

            result &= !string.IsNullOrWhiteSpace(this.ID);
            result &= !string.IsNullOrWhiteSpace(this.Oauth);
            result &= !string.IsNullOrWhiteSpace(this.TargetChannel);

            return result;
        }

        #region Connection

        /// <summary>
        /// 接続・受信・再接続のループ
        /// </summary>
        private async Task RunLoop(CancellationToken token)
        {
            TimeSpan reconnectDelay = TimeSpan.FromSeconds(1);

            while (!token.IsCancellationRequested)
            {
                bool loggedIn = false;
                bool retry = true;

                try
                {
                    retry = await this.ConnectAndReceive(token, () => { loggedIn = true; }).ConfigureAwait(false);
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    this.RaiseError("Twitchチャットとの通信でエラーが発生しました: " + ex.Message, ex);
                }
                catch
                {
                    //停止による例外は無視
                }
                finally
                {
                    bool wasConnected = this.IsConnected;
                    this.CloseConnection();
                    if (wasConnected)
                    {
                        this.SafeInvoke(() => this.OnDisconnected(this, EventArgs.Empty));
                    }
                }

                if (token.IsCancellationRequested || !retry || !this.AutoReconnect)
                {
                    break;
                }

                if (loggedIn)
                {
                    reconnectDelay = TimeSpan.FromSeconds(1);
                }

                try
                {
                    await Task.Delay(reconnectDelay, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                reconnectDelay = TimeSpan.FromTicks(Math.Min(reconnectDelay.Ticks * 2, maxReconnectDelay.Ticks));
            }

            bool stoppedByError = false;
            lock (this.stateLock)
            {
                if (!token.IsCancellationRequested)
                {
                    //認証失敗などで停止した場合
                    this.IsRunning = false;
                    stoppedByError = true;
                }
            }

            this.connected.TrySetResult(false);

            if (stoppedByError)
            {
                //IsRunning = false にしてから通知する
                this.SafeInvoke(() => this.OnError(this, new TwitchBotErrorEventArgs(
                    this.loginFailureMessage ?? "Twitchチャットから切断されたためbotを停止しました", null, true)));
            }
        }

        /// <summary>
        /// 1回分の接続と受信処理
        /// </summary>
        /// <returns>再接続を試みるべきか</returns>
        private async Task<bool> ConnectAndReceive(CancellationToken token, Action onLoggedIn)
        {
            TcpClient client = new TcpClient();
            this.tcpClient = client;

            using (token.Register(() => client.Close()))
            {
                await client.ConnectAsync(host, this.UseSsl ? sslPort : plainPort).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();

            Stream stream = client.GetStream();
            if (this.UseSsl)
            {
                SslStream sslStream = new SslStream(stream, false);
                await sslStream.AuthenticateAsClientAsync(host).ConfigureAwait(false);
                stream = sslStream;
            }

            UTF8Encoding utf8 = new UTF8Encoding(false);
            this.streamReader = new StreamReader(stream, utf8);
            this.streamWriter = new StreamWriter(stream, utf8) { NewLine = "\r\n", AutoFlush = true };

            string login = this.ID.Trim().ToLowerInvariant();
            await this.SendRawAsync("CAP REQ :twitch.tv/tags twitch.tv/commands", false).ConfigureAwait(false);
            await this.SendRawAsync($"PASS {NormalizeOauth(this.Oauth)}", false).ConfigureAwait(false);
            await this.SendRawAsync($"NICK {login}", false).ConfigureAwait(false);

            StreamReader reader = this.streamReader;

            while (!token.IsCancellationRequested)
            {
                Task<string> readTask = reader.ReadLineAsync();
                Task finished;
                using (CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    finished = await Task.WhenAny(readTask, Task.Delay(readTimeout, timeoutCts.Token)).ConfigureAwait(false);
                    //受信ごとにタイマーが残らないよう解放
                    timeoutCts.Cancel();
                }

                if (finished != readTask)
                {
                    if (token.IsCancellationRequested)
                    {
                        return false;
                    }

                    this.RaiseError("Twitchチャットからの応答がないため再接続します", null);
                    return true;
                }

                string line = await readTask.ConfigureAwait(false);

                if (line == null)
                {
                    //サーバーから切断された
                    return true;
                }

                IrcMessage irc = IrcMessage.Parse(line);
                if (irc == null)
                {
                    continue;
                }

                switch (irc.Command)
                {
                    case "PING":
                        await this.SendRawAsync("PONG :" + (irc.Trailing ?? "tmi.twitch.tv"), false).ConfigureAwait(false);
                        break;

                    case "001":
                        //ログイン成功
                        onLoggedIn();
                        await this.OnLoggedIn().ConfigureAwait(false);
                        break;

                    case "RECONNECT":
                        //サーバーメンテナンス等による再接続要求
                        return true;

                    case "NOTICE":
                        if (!this.IsConnected && IsLoginFailure(irc.Trailing))
                        {
                            this.loginFailureMessage = "Twitchへのログインに失敗しました。IDとアクセストークン（chat:read / chat:edit スコープ）を確認してください。トークンの期限切れの可能性もあります。(" + irc.Trailing + ")";
                            return false;
                        }

                        if (!string.IsNullOrEmpty(irc.Trailing))
                        {
                            this.RaiseError("Twitchからの通知: " + irc.Trailing, null);
                        }
                        break;

                    case "PRIVMSG":
                        this.HandlePrivmsg(irc);
                        break;
                }
            }

            return false;
        }

        /// <summary>
        /// ログイン完了時の処理（チャンネル参加と開始メッセージ）
        /// </summary>
        private async Task OnLoggedIn()
        {
            string channel = NormalizeChannel(this.TargetChannel);
            this.TargetChannel = channel;

            await this.SendRawAsync($"JOIN #{channel}", false).ConfigureAwait(false);

            this.IsConnected = true;
            this.connected.TrySetResult(true);
            this.SafeInvoke(() => this.OnConnected(this, EventArgs.Empty));

            //再接続時には開始メッセージを送らない
            if (!this.startMessageSent && !string.IsNullOrEmpty(this.StartMessage))
            {
                this.startMessageSent = true;
                await this.SendMessage(this.StartMessage).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// チャットメッセージの受信処理
        /// </summary>
        private void HandlePrivmsg(IrcMessage irc)
        {
            if (irc.Params.Count < 1 || irc.Trailing == null)
            {
                return;
            }

            string username = irc.Nick ?? string.Empty;
            string message = irc.Trailing;
            bool isAction = false;

            //  \u0001ACTION message\u0001  (/me コマンド)
            if (message.StartsWith("\u0001ACTION ") && message.EndsWith("\u0001"))
            {
                message = message.Substring(8, message.Length - 9);
                isAction = true;
            }

            string displayName;
            if (!irc.Tags.TryGetValue("display-name", out displayName) || string.IsNullOrEmpty(displayName))
            {
                displayName = username;
            }

            string userId;
            irc.Tags.TryGetValue("user-id", out userId);
            string messageId;
            irc.Tags.TryGetValue("id", out messageId);

            TwitchChatMessage chatMessage = new TwitchChatMessage
            {
                Message = message,
                Sender = username,
                Channel = irc.Params[0].TrimStart('#'),
                DisplayName = displayName,
                UserId = userId ?? string.Empty,
                MessageId = messageId ?? string.Empty,
                IsAction = isAction
            };

            this.SafeInvoke(() => this.OnMessage(this, chatMessage));
        }

        /// <summary>
        /// 1行送信（書き込みは排他制御）
        /// </summary>
        /// <param name="line">送信する行</param>
        /// <param name="waitForLogin">ログイン完了まで待つか</param>
        private async Task SendRawAsync(string line, bool waitForLogin)
        {
            if (waitForLogin)
            {
                if (!await this.connected.Task.ConfigureAwait(false))
                {
                    //停止済み・ログイン失敗時は送信しない
                    return;
                }
            }

            await this.sendLock.WaitAsync().ConfigureAwait(false);
            try
            {
                StreamWriter writer = this.streamWriter;
                if (writer == null)
                {
                    return;
                }

                await writer.WriteLineAsync(line).ConfigureAwait(false);
            }
            catch (Exception ex) when (waitForLogin)
            {
                //チャット送信の失敗で呼び出し元(async void のイベントハンドラ等)を落とさない
                this.RaiseError("メッセージの送信に失敗しました: " + ex.Message, ex);
            }
            finally
            {
                this.sendLock.Release();
            }
        }

        /// <summary>
        /// 接続を閉じる
        /// </summary>
        private void CloseConnection()
        {
            if (this.IsConnected)
            {
                this.IsConnected = false;
                //次回の接続まで送信を待たせる
                Interlocked.Exchange(ref this.connected, NewConnectedSource());
            }

            TcpClient client = this.tcpClient;
            this.tcpClient = null;
            this.streamWriter = null;
            this.streamReader = null;

            try
            {
                client?.Close();
            }
            catch
            {
            }
        }

        private void RaiseError(string message, Exception exception)
        {
            this.SafeInvoke(() => this.OnError(this, new TwitchBotErrorEventArgs(message, exception)));
        }

        /// <summary>
        /// イベントハンドラ内の例外で受信ループを止めない
        /// </summary>
        private void SafeInvoke(Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Console.WriteLine("TwitchBot event handler error: " + ex);
            }
        }

        private static TaskCompletionSource<bool> NewConnectedSource()
        {
            return new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private static bool IsLoginFailure(string notice)
        {
            if (notice == null)
            {
                return false;
            }

            return notice.IndexOf("Login authentication failed", StringComparison.OrdinalIgnoreCase) >= 0
                || notice.IndexOf("Improperly formatted auth", StringComparison.OrdinalIgnoreCase) >= 0
                || notice.IndexOf("Login unsuccessful", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        #endregion

        #region Normalize

        /// <summary>
        /// "oauth:" の有無にかかわらず "oauth:xxxx" 形式にする
        /// </summary>
        internal static string NormalizeOauth(string oauth)
        {
            string token = (oauth ?? string.Empty).Trim();

            if (token.StartsWith("oauth:", StringComparison.OrdinalIgnoreCase))
            {
                token = token.Substring(6);
            }

            return "oauth:" + token;
        }

        /// <summary>
        /// チャンネル名を小文字・#なしにする
        /// </summary>
        internal static string NormalizeChannel(string channel)
        {
            return (channel ?? string.Empty).Trim().TrimStart('#').ToLowerInvariant();
        }

        /// <summary>
        /// 改行の除去（IRCコマンドの混入防止）と文字数制限
        /// </summary>
        internal static string SanitizeMessage(string message)
        {
            if (string.IsNullOrEmpty(message))
            {
                return string.Empty;
            }

            string result = message.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Trim();

            if (result.Length > MaxMessageLength)
            {
                int length = MaxMessageLength;
                //サロゲートペアの途中で切らない
                if (char.IsHighSurrogate(result[length - 1]))
                {
                    length--;
                }
                result = result.Substring(0, length);
            }

            return result;
        }

        #endregion

        #region IDisposable Interface

        /// <summary>
        /// 使用中のリソースを全てクリーンアップします
        /// </summary>
        /// <param name="disposing"></param>
        protected virtual void Dispose(bool disposing)
        {
            if (!disposedValue)
            {
                if (disposing)
                {
                    this.Stop();
                }

                disposedValue = true;
            }
        }

        /// <summary>
        /// 使用中のリソースを全てクリーンアップします
        /// </summary>
        public void Dispose()
        {
            // このコードを変更しないでください。クリーンアップ コードを 'Dispose(bool disposing)' メソッドに記述します
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }

        #endregion
    }

    /// <summary>
    /// TwitchBotのエラー情報
    /// </summary>
    public class TwitchBotErrorEventArgs : EventArgs
    {
        public TwitchBotErrorEventArgs(string message, Exception exception) : this(message, exception, false)
        {
        }

        public TwitchBotErrorEventArgs(string message, Exception exception, bool isFatal)
        {
            this.Message = message;
            this.Exception = exception;
            this.IsFatal = isFatal;
        }

        /// <summary>
        /// エラー内容
        /// </summary>
        public string Message { get; private set; }

        /// <summary>
        /// 原因となった例外（ない場合はnull）
        /// </summary>
        public Exception Exception { get; private set; }

        /// <summary>
        /// このエラーによりbotが停止したか否か（認証失敗など）
        /// trueの場合 IsRunning は既に false になっています
        /// </summary>
        public bool IsFatal { get; private set; }
    }

    /// <summary>
    /// IRCv3形式(タグ付き)の1行を解析したもの
    /// </summary>
    internal class IrcMessage
    {
        public Dictionary<string, string> Tags { get; } = new Dictionary<string, string>();
        public string Prefix { get; private set; }
        public string Command { get; private set; }
        public List<string> Params { get; } = new List<string>();
        public string Trailing { get; private set; }

        /// <summary>
        /// プレフィックス "nick!user@host" のnick部分
        /// </summary>
        public string Nick
        {
            get
            {
                if (this.Prefix == null)
                {
                    return null;
                }

                int index = this.Prefix.IndexOf('!');
                return index >= 0 ? this.Prefix.Substring(0, index) : this.Prefix;
            }
        }

        public static IrcMessage Parse(string line)
        {
            if (string.IsNullOrEmpty(line))
            {
                return null;
            }

            IrcMessage result = new IrcMessage();
            int position = 0;

            if (line[position] == '@')
            {
                int end = line.IndexOf(' ', position);
                if (end < 0)
                {
                    return null;
                }

                foreach (string tag in line.Substring(1, end - 1).Split(';'))
                {
                    int equal = tag.IndexOf('=');
                    if (equal < 0)
                    {
                        result.Tags[tag] = string.Empty;
                    }
                    else
                    {
                        result.Tags[tag.Substring(0, equal)] = UnescapeTag(tag.Substring(equal + 1));
                    }
                }

                position = SkipSpaces(line, end);
            }

            if (position < line.Length && line[position] == ':')
            {
                int end = line.IndexOf(' ', position);
                if (end < 0)
                {
                    return null;
                }

                result.Prefix = line.Substring(position + 1, end - position - 1);
                position = SkipSpaces(line, end);
            }

            int commandEnd = line.IndexOf(' ', position);
            if (commandEnd < 0)
            {
                result.Command = line.Substring(position);
                return result.Command.Length == 0 ? null : result;
            }

            result.Command = line.Substring(position, commandEnd - position);
            position = SkipSpaces(line, commandEnd);

            while (position < line.Length)
            {
                if (line[position] == ':')
                {
                    result.Trailing = line.Substring(position + 1);
                    break;
                }

                int end = line.IndexOf(' ', position);
                if (end < 0)
                {
                    result.Params.Add(line.Substring(position));
                    break;
                }

                result.Params.Add(line.Substring(position, end - position));
                position = SkipSpaces(line, end);
            }

            return result;
        }

        private static int SkipSpaces(string line, int position)
        {
            while (position < line.Length && line[position] == ' ')
            {
                position++;
            }

            return position;
        }

        private static string UnescapeTag(string value)
        {
            if (value.IndexOf('\\') < 0)
            {
                return value;
            }

            StringBuilder builder = new StringBuilder(value.Length);
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (c != '\\' || i + 1 >= value.Length)
                {
                    if (c != '\\')
                    {
                        builder.Append(c);
                    }
                    continue;
                }

                char next = value[++i];
                switch (next)
                {
                    case ':': builder.Append(';'); break;
                    case 's': builder.Append(' '); break;
                    case 'r': builder.Append('\r'); break;
                    case 'n': builder.Append('\n'); break;
                    default: builder.Append(next); break;
                }
            }

            return builder.ToString();
        }
    }
}
