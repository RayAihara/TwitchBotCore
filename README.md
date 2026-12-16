# TwitchBotCore
Twitchのチャットbotのクライアントをライブラリ化したものです

使用例)

```c#
private void Main(object args[])
{
    TwitchBotCore.TwitchBot twitchBot = new TwitchBotCore.TwitchBot();
    
    twitchBot.ID = "botアカウントのTwitchID";
    twitchBot.Oauth = "botアカウントのアクセストークン";   // "oauth:" は付けても付けなくてもOK
    twitchBot.TargetChannel = "書き込み対象Twitchアカウント";
    twitchBot.StartMessage = "bot開始時に書き込まれるメッセージ";
    twitchBot.OnMessage += async (s, e) => { await TwitchBot_OnMessage(s, e); };
    twitchBot.OnError += (s, e) => Console.WriteLine(e.Message);   // 認証失敗・通信エラーの通知（任意）
    
    twitchBot.Start();
    
    Console.ReadKey();

    twitchBot.Dispose();   // Stop() でも停止できます
}

private async Task TwitchBot_OnMessage(object sender, TwitchBot.TwitchChatMessage e)
{
    if (e.Message.StartsWith("!hi"))
    {
        await twitchBot.SendMessage(e.Channel, $"Hi! {e.DisplayName}! Thank you for comming!");
    }
}
```

## 主な仕様

- 接続先は `irc.chat.twitch.tv`。既定でTLS(6697番ポート)を使います（`UseSsl = false` で従来の6667番）。
- 切断やサーバーからの `RECONNECT` 要求時は自動で再接続します（`AutoReconnect = false` で無効）。開始メッセージは最初の接続時のみ送信します。
- 送信メッセージ内の改行は空白に置き換え、Twitchの上限である500文字を超えた部分は切り捨てます。
- 受信メッセージには `Sender`（ログイン名）に加えて `DisplayName`（表示名）、`UserId`、`MessageId`、`IsAction`（/me）が入ります。
- 追加イベント: `OnConnected` / `OnDisconnected` / `OnError`

## アクセストークンの取得

以前案内していた https://twitchapps.com/tmi/ はサービス終了しました。

botアカウントの **User Access Token**（スコープ `chat:read` と `chat:edit`）が必要です。取得方法の例:

1. [Twitch Developer Console](https://dev.twitch.tv/console/apps) でアプリを登録して Client ID を発行し、
   [Twitch CLI](https://dev.twitch.tv/docs/cli/) で `twitch token -u -s "chat:read chat:edit"` を実行する（公式の方法）
2. 第三者のトークン生成サービスを使う（自己責任。トークンはパスワード同等なので取り扱いに注意）

※ ユーザーアクセストークンには有効期限があります。ログインに失敗するようになったらトークンを取り直してください（`OnError` で通知されます）。

## 参考

- [Twitch IRC Concepts](https://dev.twitch.tv/docs/chat/irc/)
- [Migrating from Twitch IRC (EventSub)](https://dev.twitch.tv/docs/chat/irc-migration/)
