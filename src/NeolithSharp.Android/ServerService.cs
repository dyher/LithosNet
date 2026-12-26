using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;

namespace NeolithSharp.Android;

/// <summary>Foreground service so the server keeps running with the
/// screen off / app backgrounded (Android native server, no Termux).</summary>
[Service(Name = "com.neolithsharp.server.ServerService", Exported = false,
    ForegroundServiceType = ForegroundService.TypeDataSync)]
public class ServerService : Service
{
    const string ChannelId = "neolithsharp-server";

    public override IBinder OnBind(Intent intent) => null;

    public override StartCommandResult OnStartCommand(Intent intent, StartCommandFlags flags, int startId)
    {
        var manager = (NotificationManager)GetSystemService(NotificationService);
        if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
        {
            var channel = new NotificationChannel(ChannelId, "NeolithSharp Server",
                NotificationImportance.Low);
            manager.CreateNotificationChannel(channel);
        }
        var open = PendingIntent.GetActivity(this, 0,
            new Intent(this, typeof(MainActivity)),
            PendingIntentFlags.Immutable);
        var builder = Build.VERSION.SdkInt >= BuildVersionCodes.O
            ? new Notification.Builder(this, ChannelId)
            : new Notification.Builder(this);
        var notification = builder
            .SetContentTitle("NeolithSharp Server")
            .SetContentText("driver 執行中（port/config 詳見 App 狀態）")
            .SetSmallIcon(global::Android.Resource.Drawable.StatNotifySync)
            .SetContentIntent(open)
            .Build();
        if (Build.VERSION.SdkInt >= BuildVersionCodes.Q)
            StartForeground(1, notification, ForegroundService.TypeDataSync);
        else
            StartForeground(1, notification);
        if (!ServerHost.Start(this))
        {
            // config 不存在等啟動失敗已 log 在 App 內；不要留著
            // 前景通知假裝 server 在跑。
            StopForeground(StopForegroundFlags.Remove);
            StopSelf();
            return StartCommandResult.NotSticky;
        }
        return StartCommandResult.Sticky;
    }

    public override void OnDestroy()
    {
        ServerHost.Stop();
        base.OnDestroy();
    }
}
