package org.netmonitor.android;

import android.app.job.JobInfo;
import android.app.job.JobScheduler;
import android.content.ComponentName;
import android.content.Context;

import org.json.JSONObject;

import java.io.ByteArrayOutputStream;
import java.io.InputStream;
import java.net.HttpURLConnection;
import java.net.URL;

final class Background {
    static final String RELEASES = "https://github.com/NitroXander/Net-Monitor/releases";

    static void schedule(Context c) {
        JobScheduler js = c.getSystemService(JobScheduler.class);
        if (js.getPendingJob(1) != null) return;
        JobInfo job = new JobInfo.Builder(1, new ComponentName(c, MonitorJob.class))
            .setPeriodic(15 * 60 * 1000L)
            .setPersisted(true)
            .build();
        js.schedule(job);
    }

    static void run(Context c) {
        Store s = Store.get(c);
        try {
            s.sync();
            s.checkAlerts();
        } catch (Exception e) {
            android.util.Log.w("NetMonitor", "Background monitoring failed", e);
        }
        String frequency = s.prefs.getString("updates", "daily");
        if (frequency.equals("never")) return;
        long last = s.prefs.getLong("lastUpdateCheck", 0);
        long now = System.currentTimeMillis();
        long interval = frequency.equals("weekly") ? 7 * 86400000L : frequency.equals("monthly") ? 30 * 86400000L : 86400000L;
        if (frequency.equals("monthly")) {
            java.util.Calendar cal = java.util.Calendar.getInstance();
            cal.setTimeInMillis(last);
            cal.add(java.util.Calendar.MONTH, 1);
            interval = cal.getTimeInMillis() - last;
        }
        if (last == 0 || now < last || now - last >= interval) {
            Update result = checkUpdates(c);
            if (result.available && !result.version.equals(s.prefs.getString("skippedUpdate", ""))
                && !result.version.equals(s.prefs.getString("notifiedUpdate", ""))) {
                s.prefs.edit().putString("notifiedUpdate", result.version).apply();
                s.alert("Update available", result.message);
            }
        }
    }

    static final class Update {
        boolean available;
        String message = "", version = "", url = RELEASES;
        String notes = "", apkName = "", apkUrl = "", digest = "", checksumsUrl = "";
        long size;
    }

    static Update savedUpdate(Context c) {
        Update u = new Update();
        Store s = Store.get(c);
        long last = s.prefs.getLong("lastUpdateCheck", 0);
        if (last > 0) u.message = "Last checked " + Store.time(last) + ".";
        try {
            String saved = s.prefs.getString("savedUpdate", "");
            if (saved.isEmpty()) return u;
            JSONObject j = new JSONObject(saved);
            u.version = j.optString("version");
            int[] latest = parse(u.version), current = parse(version(c));
            if (latest == null || current == null) return u;
            int comparison = 0;
            for (int i = 0; i < 4 && comparison == 0; i++) comparison = Integer.compare(latest[i], current[i]);
            if (comparison <= 0) return u;
            u.available = true;
            u.message = "NetMonitor " + u.version + " is available.";
            u.url = j.optString("url", RELEASES);
            u.notes = j.optString("notes");
            u.apkName = j.optString("apkName");
            u.apkUrl = j.optString("apkUrl");
            u.digest = j.optString("digest");
            u.checksumsUrl = j.optString("checksumsUrl");
            u.size = j.optLong("size");
        } catch (Exception e) {
            android.util.Log.w("NetMonitor", "Could not read saved update", e);
        }
        return u;
    }

    private static void saveUpdate(Context c, Update u) throws org.json.JSONException {
        Store s = Store.get(c);
        if (!u.available) {
            s.prefs.edit().remove("savedUpdate").apply();
            return;
        }
        JSONObject j = new JSONObject();
        j.put("version", u.version);
        j.put("url", u.url);
        j.put("notes", u.notes);
        j.put("apkName", u.apkName);
        j.put("apkUrl", u.apkUrl);
        j.put("digest", u.digest);
        j.put("checksumsUrl", u.checksumsUrl);
        j.put("size", u.size);
        s.prefs.edit().putString("savedUpdate", j.toString()).apply();
    }

    static String version(Context c) {
        try { return c.getPackageManager().getPackageInfo(c.getPackageName(), 0).versionName; }
        catch (Exception e) { return "0.1.2"; }
    }

    static Update checkUpdates(Context c) {
        Update result = new Update();
        HttpURLConnection connection = null;
        try {
            connection = (HttpURLConnection) new URL("https://api.github.com/repos/NitroXander/Net-Monitor/releases/latest").openConnection();
            connection.setConnectTimeout(15000);
            connection.setReadTimeout(15000);
            connection.setRequestProperty("User-Agent", "NetMonitor-Android");
            connection.setRequestProperty("Accept", "application/vnd.github+json");
            int code = connection.getResponseCode();
            if (code == 404) {
                result.message = "No published release was found on GitHub.";
            } else if (code == 403 || code == 429) {
                result.message = "GitHub is limiting requests. Try again later.";
                return result;
            } else {
                if (code != 200) throw new java.io.IOException("GitHub returned HTTP " + code + ".");
                ByteArrayOutputStream out = new ByteArrayOutputStream();
                try (InputStream in = connection.getInputStream()) {
                    byte[] b = new byte[8192];
                    int n;
                    while ((n = in.read(b)) != -1) {
                        out.write(b, 0, n);
                        if (out.size() > 2 * 1024 * 1024) throw new java.io.IOException("Update response is too large.");
                    }
                }
                JSONObject json = new JSONObject(out.toString("UTF-8"));
                String tag = json.optString("tag_name", "");
                int[] latest = parse(tag), current = parse(version(c));
                if (json.optBoolean("draft") || json.optBoolean("prerelease")) {
                    result.message = "No newer stable release is available.";
                } else if (latest == null || current == null) {
                    result.message = "The release version could not be read.";
                    return result;
                } else {
                    int comparison = 0;
                    for (int i = 0; i < 4 && comparison == 0; i++) comparison = Integer.compare(latest[i], current[i]);
                    if (comparison > 0) {
                        result.available = true;
                        result.version = tag;
                        result.url = RELEASES + "/tag/" + java.net.URLEncoder.encode(tag, "UTF-8");
                        result.message = "NetMonitor " + tag + " is available.";
                        result.notes = json.isNull("body") ? "" : json.optString("body", "");
                        if (result.notes.length() > 6000) result.notes = result.notes.substring(0, 6000) + "…";
                        org.json.JSONArray assets = json.optJSONArray("assets");
                        int best = -1;
                        if (assets != null) for (int i = 0; i < assets.length(); i++) {
                            JSONObject asset = assets.getJSONObject(i);
                            String name = asset.optString("name", "");
                            String lower = name.toLowerCase(java.util.Locale.ROOT);
                            String download = asset.optString("browser_download_url", "");
                            if (!Updates.trustedAsset(download)) continue;
                            if (lower.equals("sha256sums-cross-platform.txt")) result.checksumsUrl = download;
                            if (!lower.endsWith(".apk")) continue;
                            int score = 0;
                            if (lower.startsWith("netmonitor-") && lower.contains("android")) score += 10;
                            else continue;
                            if (lower.contains("release")) score += 5;
                            if (score > best) {
                                best = score;
                                result.apkName = name;
                                result.apkUrl = download;
                                result.size = asset.optLong("size", 0);
                                String digest = asset.isNull("digest") ? "" : asset.optString("digest", "");
                                result.digest = digest.startsWith("sha256:") ? digest.substring(7) : "";
                            }
                        }
                        if (result.apkUrl.isEmpty())
                            result.message += " This release does not include an Android APK.";
                    } else result.message = "NetMonitor " + version(c) + " is up to date.";
                }
            }
            saveUpdate(c, result);
            Store.get(c).prefs.edit().putLong("lastUpdateCheck", System.currentTimeMillis()).apply();
        } catch (Exception e) {
            result.message = "Could not check for updates: " + e.getMessage();
        } finally {
            if (connection != null) connection.disconnect();
        }
        return result;
    }

    static int[] parse(String value) {
        if (value == null) return null;
        value = value.trim();
        if (value.startsWith("v") || value.startsWith("V")) value = value.substring(1);
        int plus = value.indexOf('+');
        if (plus >= 0) value = value.substring(0, plus);
        if (!value.matches("\\d{1,5}(\\.\\d{1,5}){1,3}")) return null;
        String[] parts = value.split("\\.");
        int[] result = new int[4];
        for (int i = 0; i < parts.length; i++) result[i] = Integer.parseInt(parts[i]);
        return result;
    }
}
