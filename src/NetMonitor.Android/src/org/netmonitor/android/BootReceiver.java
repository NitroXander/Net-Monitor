package org.netmonitor.android;

import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;
import android.net.VpnService;

public class BootReceiver extends BroadcastReceiver {
    @Override public void onReceive(Context context, Intent intent) {
        String action = intent.getAction();
        if (!Intent.ACTION_BOOT_COMPLETED.equals(action) && !Intent.ACTION_MY_PACKAGE_REPLACED.equals(action)) return;
        Background.schedule(context);
        Store store = Store.get(context);
        if (!store.prefs.getBoolean("restoreBoot", true)) return;
        try {
            if (store.prefs.getBoolean("vpnEnabled", false) && VpnService.prepare(context) == null) {
                context.startForegroundService(new Intent(context, MonitorVpnService.class).setAction(MonitorVpnService.START));
            }
            if (store.prefs.getBoolean("backgroundMonitor", false)) {
                context.startForegroundService(new Intent(context, MonitorService.class));
            }
        } catch (RuntimeException e) {
            android.util.Log.w("NetMonitor", "Could not restore monitoring", e);
            store.alert("Monitoring", "Android prevented NetMonitor from restarting automatically. Open NetMonitor to resume monitoring.");
        }
    }
}
