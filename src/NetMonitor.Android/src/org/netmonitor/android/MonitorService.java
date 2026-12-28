package org.netmonitor.android;

import android.app.PendingIntent;
import android.app.Service;
import android.content.Intent;
import android.os.IBinder;

import java.util.concurrent.Executors;
import java.util.concurrent.ScheduledExecutorService;
import java.util.concurrent.TimeUnit;

public class MonitorService extends Service {
    static final String STOP = "org.netmonitor.android.STOP_MONITOR";
    static volatile boolean running;
    private ScheduledExecutorService executor;

    @Override public int onStartCommand(Intent intent, int flags, int startId) {
        Store store = Store.get(this);
        if (intent != null && STOP.equals(intent.getAction())) {
            store.prefs.edit().putBoolean("backgroundMonitor", false).apply();
            stopSelf();
            return START_NOT_STICKY;
        }
        PendingIntent stop = PendingIntent.getService(this, 2,
            new Intent(this, MonitorService.class).setAction(STOP),
            PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE);
        startForeground(11, store.serviceNotification("NetMonitor is monitoring traffic",
            "Recording data usage and checking data plan limits.", stop));
        running = true;
        if (executor == null) {
            executor = Executors.newSingleThreadScheduledExecutor();
            executor.scheduleWithFixedDelay(() -> Background.run(getApplicationContext()), 0, 1, TimeUnit.MINUTES);
        }
        return START_STICKY;
    }

    @Override public void onDestroy() {
        running = false;
        if (executor != null) executor.shutdownNow();
        executor = null;
        stopForeground(STOP_FOREGROUND_REMOVE);
        super.onDestroy();
    }

    @Override public IBinder onBind(Intent intent) { return null; }
}
