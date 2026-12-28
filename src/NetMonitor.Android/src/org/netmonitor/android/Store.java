package org.netmonitor.android;

import android.app.AppOpsManager;
import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.app.usage.NetworkStats;
import android.app.usage.NetworkStatsManager;
import android.content.ContentValues;
import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;
import android.content.pm.ApplicationInfo;
import android.content.pm.PackageManager;
import android.database.Cursor;
import android.database.sqlite.SQLiteDatabase;
import android.database.sqlite.SQLiteOpenHelper;
import android.net.ConnectivityManager;
import android.os.Process;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.Calendar;
import java.util.Collections;
import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;

final class Store extends SQLiteOpenHelper {
    static final int ALLOW = 0, BLOCK = 1, LOCAL = 2;
    static final int ALL_NETWORKS = -1;
    private static Store instance;
    final Context context;
    final SharedPreferences prefs;
    private final Map<Integer, String> names = new HashMap<>();

    static synchronized Store get(Context c) {
        if (instance == null) instance = new Store(c.getApplicationContext());
        return instance;
    }

    private Store(Context c) {
        super(c, "netmonitor.db", null, 1);
        context = c;
        prefs = c.getSharedPreferences("settings", Context.MODE_PRIVATE);
        NotificationManager nm = c.getSystemService(NotificationManager.class);
        nm.createNotificationChannel(new NotificationChannel("service", "Monitoring service", NotificationManager.IMPORTANCE_LOW));
        nm.createNotificationChannel(new NotificationChannel("alerts", "Network alerts", NotificationManager.IMPORTANCE_DEFAULT));
    }

    @Override public void onCreate(SQLiteDatabase db) {
        db.execSQL("CREATE TABLE usage(start INTEGER NOT NULL, end INTEGER NOT NULL, uid INTEGER NOT NULL, network INTEGER NOT NULL, rx INTEGER NOT NULL, tx INTEGER NOT NULL, PRIMARY KEY(start,end,uid,network))");
        db.execSQL("CREATE INDEX usage_start ON usage(start)");
        db.execSQL("CREATE TABLE alerts(id INTEGER PRIMARY KEY AUTOINCREMENT, time INTEGER NOT NULL, kind TEXT NOT NULL, message TEXT NOT NULL, seen INTEGER NOT NULL DEFAULT 0)");
        db.execSQL("CREATE TABLE connections(id INTEGER PRIMARY KEY AUTOINCREMENT, uid INTEGER NOT NULL, protocol TEXT NOT NULL, remote TEXT NOT NULL, port INTEGER NOT NULL, host TEXT NOT NULL, country TEXT NOT NULL, first INTEGER NOT NULL, last INTEGER NOT NULL, rx INTEGER NOT NULL, tx INTEGER NOT NULL, status TEXT NOT NULL)");
        db.execSQL("CREATE TABLE geo(start BLOB PRIMARY KEY, end BLOB NOT NULL, country TEXT NOT NULL)");
    }

    @Override public void onUpgrade(SQLiteDatabase db, int oldVersion, int newVersion) { }

    static final class Usage {
        int uid;
        long rx, tx;
        String name = "";
        Usage(int uid) { this.uid = uid; }
    }

    static final class Report {
        long from, to, rx, tx, wifi, mobile, ethernet;
        long[] in = new long[0], out = new long[0];
        List<Usage> apps = new ArrayList<>();
        String error = "";
    }

    static final class Alert {
        long id, time;
        String kind, message;
        boolean seen;
    }

    boolean hasUsageAccess() {
        AppOpsManager ops = context.getSystemService(AppOpsManager.class);
        int mode = ops.unsafeCheckOpNoThrow(AppOpsManager.OPSTR_GET_USAGE_STATS, Process.myUid(), context.getPackageName());
        if (mode == AppOpsManager.MODE_DEFAULT)
            return context.checkSelfPermission(android.Manifest.permission.PACKAGE_USAGE_STATS) == PackageManager.PERMISSION_GRANTED;
        return mode == AppOpsManager.MODE_ALLOWED;
    }

    private static final int[] NETWORKS = {
        ConnectivityManager.TYPE_WIFI, ConnectivityManager.TYPE_MOBILE, ConnectivityManager.TYPE_ETHERNET
    };

    synchronized void sync() {
        sync(false);
    }

    synchronized void sync(boolean force) {
        if (!hasUsageAccess()) return;
        long now = System.currentTimeMillis();
        long last = prefs.getLong("lastSync", 0);
        if (!force && last > 0 && now >= last && now - last < 30000) return;
        long retention = prefs.getInt("retention", 30) * 86400000L;
        long from = last == 0 ? now - retention : Math.max(now - retention, last - 3 * 86400000L);
        // Expand the query so that buckets overlapping the beginning are included.
        from -= 86400000L;
        long cleared = prefs.getLong("historyCleared", 0);
        NetworkStatsManager nsm = context.getSystemService(NetworkStatsManager.class);
        SQLiteDatabase db = getWritableDatabase();

        List<ContentValues> rows = new ArrayList<>();
        boolean success = true;
        for (int network : NETWORKS) {
            try (NetworkStats stats = nsm.queryDetails(network, null, from, now)) {
                if (stats == null) continue;
                NetworkStats.Bucket b = new NetworkStats.Bucket();
                while (stats.hasNextBucket()) {
                    if (!stats.getNextBucket(b)) break;
                    if (b.getRxBytes() == 0 && b.getTxBytes() == 0) continue;
                    if (b.getEndTimeStamp() <= cleared) continue;
                    ContentValues v = new ContentValues();
                    v.put("start", b.getStartTimeStamp());
                    v.put("end", b.getEndTimeStamp());
                    v.put("uid", b.getUid());
                    v.put("network", network);
                    v.put("rx", b.getRxBytes());
                    v.put("tx", b.getTxBytes());
                    rows.add(v);
                }
            } catch (Exception e) {
                if (network != ConnectivityManager.TYPE_ETHERNET) success = false;
                android.util.Log.w("NetMonitor", "Could not read network statistics for " + network, e);
            }
        }

        // Aggregate duplicate buckets before replacing the stored interval.
        Map<String, ContentValues> merged = new HashMap<>();
        for (ContentValues v : rows) {
            String key = v.getAsLong("start") + ":" + v.getAsLong("end") + ":" + v.getAsInteger("uid") + ":" + v.getAsInteger("network");
            ContentValues old = merged.get(key);
            if (old == null) merged.put(key, v);
            else {
                old.put("rx", old.getAsLong("rx") + v.getAsLong("rx"));
                old.put("tx", old.getAsLong("tx") + v.getAsLong("tx"));
            }
        }

        db.beginTransaction();
        try {
            for (ContentValues v : merged.values()) {
                long start = v.getAsLong("start");
                long end = v.getAsLong("end");
                // Replace overlapping older records for the same app and network.
                db.delete("usage", "uid=? AND network=? AND start<? AND end>?",
                    new String[]{String.valueOf(v.getAsInteger("uid")), String.valueOf(v.getAsInteger("network")),
                        String.valueOf(end), String.valueOf(start)});
                db.insertWithOnConflict("usage", null, v, SQLiteDatabase.CONFLICT_REPLACE);
            }
            db.delete("usage", "end<?", new String[]{String.valueOf(now - retention)});
            db.delete("connections", "last<?", new String[]{String.valueOf(now - retention)});
            db.delete("alerts", "time<?", new String[]{String.valueOf(now - retention)});
            db.setTransactionSuccessful();
        } finally {
            db.endTransaction();
        }
        if (success) prefs.edit().putLong("lastSync", now).apply();
    }

    Report report(long from, long to, int network, Integer uidFilter) {
        return report(from, to, network, uidFilter, false);
    }

    Report report(long from, long to, int network, Integer uidFilter, boolean includeChart) {
        return report(from, to, network, uidFilter, includeChart, false);
    }

    Report report(long from, long to, int network, Integer uidFilter, boolean includeChart, boolean ignoreCleared) {
        Report r = new Report();
        r.from = from;
        r.to = to;
        int count = 24;
        r.in = new long[count];
        r.out = new long[count];
        Map<Integer, Usage> apps = new HashMap<>();
        long cleared = ignoreCleared ? 0 : prefs.getLong("historyCleared", 0);
        long effectiveFrom = Math.max(from, cleared);
        if (effectiveFrom >= to) return r;

        // System summaries interpolate partial buckets, giving more accurate totals for short ranges.
        boolean system = false;
        if (hasUsageAccess()) {
            NetworkStatsManager nsm = context.getSystemService(NetworkStatsManager.class);
            int successes = 0;
            for (int n : NETWORKS) {
                if (network != ALL_NETWORKS && network != n) continue;
                try (NetworkStats stats = nsm.querySummary(n, null, effectiveFrom, to)) {
                    if (stats == null) continue;
                    successes++;
                    NetworkStats.Bucket b = new NetworkStats.Bucket();
                    while (stats.hasNextBucket()) {
                        if (!stats.getNextBucket(b)) break;
                        if (uidFilter != null && b.getUid() != uidFilter) continue;
                        add(r, apps, b.getUid(), n, b.getRxBytes(), b.getTxBytes());
                    }
                } catch (Exception e) {
                    if (n != ConnectivityManager.TYPE_ETHERNET)
                        r.error = "Could not read network usage: " + e.getMessage();
                }
            }
            system = successes > 0;
        }

        String where = "end>? AND start<?";
        List<String> args = new ArrayList<>();
        args.add(String.valueOf(effectiveFrom));
        args.add(String.valueOf(to));
        if (network != ALL_NETWORKS) {
            where += " AND network=?";
            args.add(String.valueOf(network));
        }
        if (uidFilter != null) {
            where += " AND uid=?";
            args.add(String.valueOf(uidFilter));
        }
        try (Cursor c = getReadableDatabase().rawQuery("SELECT start,end,uid,network,rx,tx FROM usage WHERE " + where,
                args.toArray(new String[0]))) {
            while (c.moveToNext()) {
                long start = c.getLong(0), end = c.getLong(1);
                long overlapStart = Math.max(start, effectiveFrom), overlapEnd = Math.min(end, to);
                double fraction = end > start ? (overlapEnd - overlapStart) / (double) (end - start) : 1;
                long rx = Math.round(c.getLong(4) * fraction);
                long tx = Math.round(c.getLong(5) * fraction);
                if (!system) add(r, apps, c.getInt(2), c.getInt(3), rx, tx);

                int first = index(overlapStart, effectiveFrom, to, count);
                int last = index(Math.max(overlapStart, overlapEnd - 1), effectiveFrom, to, count);
                long distributedIn = 0, distributedOut = 0;
                double totalSpan = Math.max(1, overlapEnd - overlapStart);
                for (int i = first; i <= last; i++) {
                    double bs = effectiveFrom + (to - effectiveFrom) * (double) i / count;
                    double be = effectiveFrom + (to - effectiveFrom) * (double) (i + 1) / count;
                    double part = Math.max(0, Math.min(be, overlapEnd) - Math.max(bs, overlapStart)) / totalSpan;
                    long a = i == last ? rx - distributedIn : Math.round(rx * part);
                    long b = i == last ? tx - distributedOut : Math.round(tx * part);
                    r.in[i] += a;
                    r.out[i] += b;
                    distributedIn += a;
                    distributedOut += b;
                }
            }
        }
        if (includeChart && system) {
            // Android omits incomplete buckets from queryDetails. Summary queries interpolate them,
            // including the current two-hour interval.
            Arrays.fill(r.in, 0);
            Arrays.fill(r.out, 0);
            NetworkStatsManager nsm = context.getSystemService(NetworkStatsManager.class);
            long span = to - effectiveFrom;
            for (int i = 0; i < count; i++) {
                long start = effectiveFrom + span * i / count;
                long end = effectiveFrom + span * (i + 1) / count;
                if (end <= start) continue;
                for (int n : NETWORKS) {
                    if (network != ALL_NETWORKS && network != n) continue;
                    if (n == ConnectivityManager.TYPE_WIFI && r.wifi == 0) continue;
                    if (n == ConnectivityManager.TYPE_MOBILE && r.mobile == 0) continue;
                    if (n == ConnectivityManager.TYPE_ETHERNET && r.ethernet == 0) continue;
                    try (NetworkStats stats = nsm.querySummary(n, null, start, end)) {
                        if (stats == null) continue;
                        NetworkStats.Bucket b = new NetworkStats.Bucket();
                        while (stats.hasNextBucket() && stats.getNextBucket(b)) {
                            if (uidFilter != null && b.getUid() != uidFilter) continue;
                            r.in[i] += b.getRxBytes();
                            r.out[i] += b.getTxBytes();
                        }
                    } catch (Exception e) {
                        android.util.Log.w("NetMonitor", "Could not read traffic chart", e);
                    }
                }
            }
        }
        for (Usage u : apps.values()) {
            u.name = appName(u.uid);
            r.apps.add(u);
        }
        Collections.sort(r.apps, (a, b) -> Long.compare(b.rx + b.tx, a.rx + a.tx));
        return r;
    }

    private static int index(long time, long from, long to, int count) {
        int i = (int) ((time - from) * (double) count / Math.max(1, to - from));
        return Math.max(0, Math.min(count - 1, i));
    }

    private static void add(Report r, Map<Integer, Usage> apps, int uid, int network, long rx, long tx) {
        Usage u = apps.get(uid);
        if (u == null) {
            u = new Usage(uid);
            apps.put(uid, u);
        }
        u.rx += rx;
        u.tx += tx;
        r.rx += rx;
        r.tx += tx;
        if (network == ConnectivityManager.TYPE_WIFI) r.wifi += rx + tx;
        else if (network == ConnectivityManager.TYPE_MOBILE) r.mobile += rx + tx;
        else r.ethernet += rx + tx;
    }

    String appName(int uid) {
        synchronized (names) {
            if (names.containsKey(uid)) return names.get(uid);
        }
        String name = resolveName(uid);
        synchronized (names) { names.put(uid, name); }
        return name;
    }

    private String resolveName(int uid) {
        String name;
        if (uid == NetworkStats.Bucket.UID_REMOVED) name = "Removed applications";
        else if (uid == NetworkStats.Bucket.UID_TETHERING) name = "Tethering";
        else if (uid == -1) name = "Unknown application";
        else if (uid == 0) name = "Root";
        else if (uid == 1000) name = "Android system";
        else {
            PackageManager pm = context.getPackageManager();
            String[] packages = pm.getPackagesForUid(uid);
            if (packages != null && packages.length > 0) {
                List<String> labels = new ArrayList<>();
                for (String p : packages) {
                    try {
                        ApplicationInfo info = pm.getApplicationInfo(p, 0);
                        labels.add(pm.getApplicationLabel(info).toString());
                    } catch (PackageManager.NameNotFoundException e) {
                        labels.add(p);
                    }
                }
                name = android.text.TextUtils.join(", ", labels);
            } else name = "System UID " + uid;
        }
        return name;
    }

    private static final class PackageEntry {
        final String[] packages;
        final long time = android.os.SystemClock.elapsedRealtime();
        PackageEntry(String[] packages) { this.packages = packages; }
    }
    private final java.util.concurrent.ConcurrentHashMap<Integer, PackageEntry> packageCache = new java.util.concurrent.ConcurrentHashMap<>();

    String[] packagesForUid(int uid) {
        PackageEntry e = packageCache.get(uid);
        if (e != null && android.os.SystemClock.elapsedRealtime() - e.time < 10000) return e.packages;
        String[] packages = context.getPackageManager().getPackagesForUid(uid);
        if (packages != null) java.util.Arrays.sort(packages);
        if (packageCache.size() > 1000) packageCache.clear();
        packageCache.put(uid, new PackageEntry(packages));
        return packages;
    }

    void invalidateApps() {
        packageCache.clear();
        synchronized (names) { names.clear(); }
    }

    String uidKey(int uid) {
        String[] packages = packagesForUid(uid);
        if (packages != null && packages.length > 0) {
            return packages[0];
        }
        return "uid:" + uid;
    }

    int rule(int uid) {
        if (uid < 0) return prefs.getBoolean("blockAll", false) || prefs.getBoolean("blockUnknown", false) ? BLOCK : ALLOW;
        if (prefs.getBoolean("blockAll", false)) return BLOCK;
        String[] packages = packagesForUid(uid);
        int result = ALLOW;
        if (packages == null || packages.length == 0) {
            result = readRule("uid:" + uid);
        } else {
            for (String p : packages) {
                int r = readRule(p);
                if (r == BLOCK) return BLOCK;
                if (r == LOCAL) result = LOCAL;
            }
        }
        return result;
    }

    int readRule(String key) {
        long expiry = prefs.getLong("expiry:" + key, 0);
        if (expiry > 0 && expiry <= System.currentTimeMillis()) {
            prefs.edit().remove("rule:" + key).remove("expiry:" + key).apply();
            return ALLOW;
        }
        return prefs.getInt("rule:" + key, ALLOW);
    }

    void setRule(String key, int mode, long expiry) {
        prefs.edit().putInt("rule:" + key, mode).putLong("expiry:" + key, expiry).apply();
        MonitorVpnService.policyChanged();
    }

    long limit(int uid, boolean download) {
        String[] packages = packagesForUid(uid);
        long result = 0;
        if (packages == null || packages.length == 0)
            return prefs.getLong((download ? "down:" : "up:") + "uid:" + uid, 0);
        for (String p : packages) {
            long v = prefs.getLong((download ? "down:" : "up:") + "uid:" + uid, 0);
            v = Math.max(v, prefs.getLong((download ? "down:" : "up:") + p, 0));
            if (v > 0 && (result == 0 || v < result)) result = v;
        }
        return result;
    }

    void setLimits(String key, long down, long up) {
        prefs.edit().putLong("down:" + key, down).putLong("up:" + key, up).apply();
    }

    static long dayStart() {
        Calendar c = Calendar.getInstance();
        c.set(Calendar.HOUR_OF_DAY, 0);
        c.set(Calendar.MINUTE, 0);
        c.set(Calendar.SECOND, 0);
        c.set(Calendar.MILLISECOND, 0);
        return c.getTimeInMillis();
    }

    long monthStart() {
        Calendar c = Calendar.getInstance();
        c.setTimeInMillis(dayStart());
        int day = prefs.getInt("billingDay", 1);
        if (c.get(Calendar.DAY_OF_MONTH) < day) c.add(Calendar.MONTH, -1);
        c.set(Calendar.DAY_OF_MONTH, day);
        return c.getTimeInMillis();
    }

    long monthReset() {
        Calendar c = Calendar.getInstance();
        c.setTimeInMillis(monthStart());
        c.add(Calendar.MONTH, 1);
        return c.getTimeInMillis();
    }

    long planUsage(long from) {
        int network = prefs.getBoolean("mobileOnly", false) ? ConnectivityManager.TYPE_MOBILE : ALL_NETWORKS;
        Report r = report(from, System.currentTimeMillis(), network, null, false, true);
        return r.rx + r.tx;
    }

    synchronized void checkAlerts() {
        checkNetwork();
        if (!hasUsageAccess()) return;
        long now = System.currentTimeMillis();
        checkPlan("daily", dayStart(), prefs.getLong("dailyLimit", 0));
        checkPlan("monthly", monthStart(), prefs.getLong("monthlyLimit", 0));

        Report recent = report(now - 3600000L, now, ALL_NETWORKS, null);
        Set<String> known = new HashSet<>(prefs.getStringSet("knownApps", Collections.emptySet()));
        boolean baseline = !prefs.getBoolean("knownInitialized", false);
        boolean changed = false;
        for (Usage u : recent.apps) {
            String key = uidKey(u.uid);
            if (known.add(key)) {
                changed = true;
                if (!baseline && prefs.getBoolean("notifyNew", true))
                    alert("New application", u.name + " started using the network.");
            }
            if (prefs.getBoolean("notifyUnusual", true) && u.rx + u.tx >= 200L * 1024 * 1024) {
                String k = "unusual:" + key;
                if (now - prefs.getLong(k, 0) >= 3600000L) {
                    prefs.edit().putLong(k, now).apply();
                    alert("High traffic", u.name + " transferred " + size(u.rx + u.tx) + " in the last hour.");
                }
            }
        }
        if (changed || baseline)
            prefs.edit().putStringSet("knownApps", known).putBoolean("knownInitialized", true).apply();
    }

    private void checkNetwork() {
        try {
            ConnectivityManager cm = context.getSystemService(ConnectivityManager.class);
            android.net.Network active = DeviceInfo.underlying(cm);
            String type = "Offline", dns = "";
            if (active != null) {
                type = DeviceInfo.transport(cm.getNetworkCapabilities(active));
                android.net.LinkProperties lp = cm.getLinkProperties(active);
                if (lp != null) {
                    List<String> servers = new ArrayList<>();
                    for (java.net.InetAddress a : lp.getDnsServers()) servers.add(a.getHostAddress());
                    Collections.sort(servers);
                    dns = android.text.TextUtils.join(", ", servers);
                }
            }
            String previous = prefs.getString("lastNetwork", null);
            String previousDns = prefs.getString("lastDns", "");
            if (previous != null && prefs.getBoolean("notifyNetwork", true)) {
                if (!previous.equals(type))
                    alert("Network changed", "Network changed from " + previous + " to " + type + ".");
                else if (!previousDns.equals(dns))
                    alert("Network changed", type + " DNS servers changed to " + (dns.isEmpty() ? "none" : dns) + ".");
            }
            if (!type.equals(previous) || !dns.equals(previousDns))
                prefs.edit().putString("lastNetwork", type).putString("lastDns", dns).apply();
        } catch (RuntimeException e) {
            android.util.Log.w("NetMonitor", "Could not check network", e);
        }
    }

    private void checkPlan(String period, long start, long limit) {
        if (limit <= 0) return;
        long used = planUsage(start);
        int warning = prefs.getInt("warning", 80);
        double percent = used * 100.0 / limit;
        int level = percent >= 100 ? 100 : percent >= warning ? warning : 0;
        if (level == 0) return;
        String key = start + ":" + limit + ":" + level;
        if (key.equals(prefs.getString("notified:" + period, ""))) return;
        prefs.edit().putString("notified:" + period, key).apply();
        if (prefs.getBoolean("notifyPlan", true))
            alert("Data plan", (period.equals("daily") ? "Daily" : "Monthly") + " usage: " + size(used) + " of " + size(limit)
                + String.format(Locale.US, " (%.0f%%).", percent));
    }

    void alert(String kind, String message) {
        ContentValues v = new ContentValues();
        v.put("time", System.currentTimeMillis());
        v.put("kind", kind);
        v.put("message", message);
        long id = getWritableDatabase().insert("alerts", null, v);
        getWritableDatabase().execSQL("DELETE FROM alerts WHERE id <= (SELECT MAX(id)-1000 FROM alerts)");
        if (!prefs.getBoolean("notifications", true)) return;
        if (prefs.getLong("snoozeUntil", 0) > System.currentTimeMillis()) return;
        NotificationManager nm = context.getSystemService(NotificationManager.class);
        Notification n = new Notification.Builder(context, "alerts")
            .setSmallIcon(R.drawable.ic_notification)
            .setContentTitle(kind)
            .setContentText(message)
            .setStyle(new Notification.BigTextStyle().bigText(message))
            .setContentIntent(openIntent(context, kind.equals("Update available") ? "Settings" :
                kind.equals("Data plan") ? "Data plan" : "Alerts"))
            .setAutoCancel(true)
            .build();
        try { nm.notify((int) (1000 + id % 100000), n); }
        catch (SecurityException ignored) { }
    }

    static PendingIntent openIntent(Context c, String page) {
        Intent i = new Intent(c, MainActivity.class).putExtra("page", page)
            .addFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP | Intent.FLAG_ACTIVITY_CLEAR_TOP);
        return PendingIntent.getActivity(c, page.hashCode(), i, PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE);
    }

    Notification serviceNotification(String title, String text, PendingIntent stop) {
        Notification.Builder b = new Notification.Builder(context, "service")
            .setSmallIcon(R.drawable.ic_notification)
            .setContentTitle(title)
            .setContentText(text)
            .setContentIntent(openIntent(context, "Overview"))
            .setOngoing(true);
        if (stop != null) b.addAction(new Notification.Action.Builder(null, "Stop", stop).build());
        return b.build();
    }

    int unreadAlerts() {
        try (Cursor c = getReadableDatabase().rawQuery("SELECT COUNT(*) FROM alerts WHERE seen=0", null)) {
            return c.moveToFirst() ? c.getInt(0) : 0;
        }
    }

    List<Alert> alerts() {
        List<Alert> list = new ArrayList<>();
        try (Cursor c = getReadableDatabase().rawQuery("SELECT id,time,kind,message,seen FROM alerts ORDER BY id DESC LIMIT 300", null)) {
            while (c.moveToNext()) {
                Alert a = new Alert();
                a.id = c.getLong(0);
                a.time = c.getLong(1);
                a.kind = c.getString(2);
                a.message = c.getString(3);
                a.seen = c.getInt(4) != 0;
                list.add(a);
            }
        }
        return list;
    }

    synchronized void clearHistory() {
        SQLiteDatabase db = getWritableDatabase();
        db.delete("usage", null, null);
        db.delete("connections", null, null);
        prefs.edit().putLong("historyCleared", System.currentTimeMillis()).apply();
    }

    static String size(double bytes) {
        String[] units = {"B", "KB", "MB", "GB", "TB"};
        int i = 0;
        while (bytes >= 1024 && i < units.length - 1) { bytes /= 1024; i++; }
        return String.format(Locale.US, i == 0 || bytes >= 100 ? "%.0f %s" : "%.1f %s", bytes, units[i]);
    }

    static String time(long millis) {
        return new java.text.SimpleDateFormat("yyyy-MM-dd HH:mm", Locale.getDefault()).format(new java.util.Date(millis));
    }
}
