package org.netmonitor.android;

import android.app.job.JobParameters;
import android.app.job.JobService;

public class MonitorJob extends JobService {
    @Override public boolean onStartJob(JobParameters params) {
        new Thread(() -> {
            try { Background.run(getApplicationContext()); }
            finally { jobFinished(params, false); }
        }, "NetMonitor job").start();
        return true;
    }

    @Override public boolean onStopJob(JobParameters params) {
        return true;
    }
}
