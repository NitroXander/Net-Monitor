package org.netmonitor.android;

import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;
import android.content.pm.PackageInstaller;

public class UpdateReceiver extends BroadcastReceiver {
    @Override public void onReceive(Context context, Intent intent) {
        int result = intent.getIntExtra(PackageInstaller.EXTRA_STATUS, PackageInstaller.STATUS_FAILURE);
        if (result == PackageInstaller.STATUS_PENDING_USER_ACTION) {
            Intent confirm = intent.getParcelableExtra(Intent.EXTRA_INTENT);
            if (confirm != null) {
                confirm.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
                try {
                    context.startActivity(confirm);
                    Updates.status = "Confirm the update in Android's installer.";
                } catch (RuntimeException e) {
                    Updates.status = "Could not open Android's installer: " + e.getMessage();
                }
            }
        } else if (result == PackageInstaller.STATUS_SUCCESS) {
            Updates.status = "Update installed.";
        } else {
            String message = intent.getStringExtra(PackageInstaller.EXTRA_STATUS_MESSAGE);
            Updates.status = "Update was not installed" + (message == null ? "." : ": " + message);
        }
    }
}
