package org.netmonitor.android;

import android.database.Cursor;
import android.database.sqlite.SQLiteDatabase;
import android.database.sqlite.SQLiteStatement;

import java.io.BufferedReader;
import java.io.IOException;
import java.io.InputStreamReader;
import java.net.HttpURLConnection;
import java.net.InetAddress;
import java.net.URL;
import java.nio.charset.StandardCharsets;
import java.text.SimpleDateFormat;
import java.util.Calendar;
import java.util.Locale;
import java.util.TimeZone;
import java.util.zip.GZIPInputStream;

final class Geo {
    static volatile boolean downloading;
    static volatile String error = "";
    private static android.database.sqlite.SQLiteOpenHelper database;

    // Keep long database imports from blocking connection recording and the UI.
    private static synchronized SQLiteDatabase db(Store store) {
        if (database == null) {
            database = new android.database.sqlite.SQLiteOpenHelper(store.context, "geo.db", null, 1) {
                @Override public void onCreate(SQLiteDatabase db) {
                    db.execSQL("CREATE TABLE geo(start BLOB PRIMARY KEY, end BLOB NOT NULL, country TEXT NOT NULL)");
                }
                @Override public void onUpgrade(SQLiteDatabase db, int oldVersion, int newVersion) { }
            };
            database.setWriteAheadLoggingEnabled(true);
        }
        return database.getWritableDatabase();
    }

    private static final MapCache cache = new MapCache();

    private static final class MapCache extends java.util.LinkedHashMap<String, String> {
        MapCache() { super(256, 0.75f, true); }
        @Override protected boolean removeEldestEntry(java.util.Map.Entry<String, String> e) { return size() > 2048; }
    }

    static byte[] key(InetAddress address) {
        byte[] b = address.getAddress();
        if (b.length == 16) return b;
        byte[] mapped = new byte[16];
        mapped[10] = mapped[11] = (byte) 255;
        System.arraycopy(b, 0, mapped, 12, 4);
        return mapped;
    }

    static String lookup(Store store, InetAddress address) {
        if (Packets.isLocal(address)) return "LAN";
        byte[] k = key(address);
        return lookupKey(store, k);
    }

    private static String lookupKey(Store store, byte[] k) {
        StringBuilder hex = new StringBuilder();
        final char[] digits = "0123456789abcdef".toCharArray();
        for (byte b : k) hex.append(digits[(b >> 4) & 15]).append(digits[b & 15]);
        String cacheKey = hex.toString();
        synchronized (cache) {
            String cached = cache.get(cacheKey);
            if (cached != null) return cached;
        }
        SQLiteDatabase db = db(store);
        String result = "";
        try (Cursor c = db.rawQuery("SELECT end,country FROM geo WHERE start<=X'" + hex + "' ORDER BY start DESC LIMIT 1", null)) {
            if (c.moveToNext()) {
                byte[] end = c.getBlob(0);
                result = c.getString(1);
                for (int i = 0; i < 16; i++) {
                    int a = end[i] & 255, b = k[i] & 255;
                    if (a != b) {
                        if (a < b) result = "";
                        break;
                    }
                }
            }
        }
        if (!result.isEmpty()) synchronized (cache) { cache.put(cacheKey, result); }
        return result;
    }

    static boolean available(Store store) {
        try (Cursor c = db(store).rawQuery("SELECT 1 FROM geo LIMIT 1", null)) {
            return c.moveToFirst();
        }
    }

    private static void importDatabase(SQLiteDatabase db, java.io.File file) throws IOException {
        db.beginTransaction();
        try (BufferedReader reader = new BufferedReader(new InputStreamReader(
                new GZIPInputStream(new java.io.FileInputStream(file)), StandardCharsets.UTF_8))) {
            db.delete("geo", null, null);
            SQLiteStatement insert = db.compileStatement("INSERT OR IGNORE INTO geo(start,end,country) VALUES(?,?,?)");
            try {
                String line;
                int count = 0;
                while ((line = reader.readLine()) != null) {
                    String[] p = line.split(",");
                    if (p.length < 3) continue;
                    // Only parse literal IP addresses from the database.
                    if (!literal(p[0]) || !literal(p[1])) continue;
                    insert.bindBlob(1, key(android.net.InetAddresses.parseNumericAddress(p[0])));
                    insert.bindBlob(2, key(android.net.InetAddresses.parseNumericAddress(p[1])));
                    insert.bindString(3, p[2].trim());
                    insert.executeInsert();
                    count++;
                }
                if (count == 0) throw new IOException("The country database is empty.");
            } finally {
                insert.close();
            }
            db.setTransactionSuccessful();
        } finally {
            db.endTransaction();
        }
    }

    private static boolean literal(String s) {
        if (s.isEmpty()) return false;
        for (int i = 0; i < s.length(); i++) {
            char c = s.charAt(i);
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F') || c == ':' || c == '.'))
                return false;
        }
        return true;
    }

    static void download(Store store) {
        synchronized (Geo.class) {
            if (downloading) return;
            downloading = true;
            error = "";
        }
        new Thread(() -> {
            HttpURLConnection connection = null;
            try {
                Calendar cal = Calendar.getInstance(TimeZone.getTimeZone("UTC"));
                SimpleDateFormat format = new SimpleDateFormat("yyyy-MM", Locale.US);
                format.setTimeZone(TimeZone.getTimeZone("UTC"));
                for (int i = 0; i < 2; i++) {
                    URL url = new URL("https://download.db-ip.com/free/dbip-country-lite-" + format.format(cal.getTime()) + ".csv.gz");
                    connection = (HttpURLConnection) url.openConnection();
                    connection.setConnectTimeout(15000);
                    connection.setReadTimeout(30000);
                    connection.setRequestProperty("User-Agent", "NetMonitor-Android");
                    if (connection.getResponseCode() == 200) break;
                    connection.disconnect();
                    connection = null;
                    cal.add(Calendar.MONTH, -1);
                }
                if (connection == null) throw new IOException("The DB-IP country database could not be downloaded.");
                SQLiteDatabase db = db(store);
                // Download completely before starting the database transaction.
                java.io.File temp = java.io.File.createTempFile("geo", ".gz", store.context.getCacheDir());
                try {
                    try (java.io.InputStream in = connection.getInputStream();
                         java.io.OutputStream out = new java.io.FileOutputStream(temp)) {
                        byte[] buffer = new byte[65536];
                        int n;
                        long total = 0;
                        while ((n = in.read(buffer)) != -1) {
                            total += n;
                            if (total > 100L * 1024 * 1024) throw new IOException("The country database is too large.");
                            out.write(buffer, 0, n);
                        }
                    }
                    importDatabase(db, temp);
                } finally {
                    temp.delete();
                }
                synchronized (cache) { cache.clear(); }
                store.prefs.edit().putLong("geoUpdated", System.currentTimeMillis()).apply();
            } catch (Exception e) {
                error = e.getMessage() == null ? e.toString() : e.getMessage();
            } finally {
                if (connection != null) connection.disconnect();
                downloading = false;
            }
        }, "NetMonitor GeoIP").start();
    }
}
