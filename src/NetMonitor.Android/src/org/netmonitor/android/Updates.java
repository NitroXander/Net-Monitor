package org.netmonitor.android;

import android.app.Activity;
import android.app.PendingIntent;
import android.content.Context;
import android.content.Intent;
import android.content.pm.PackageInfo;
import android.content.pm.PackageInstaller;
import android.content.pm.PackageManager;
import android.content.pm.Signature;
import android.net.Uri;
import android.os.Build;
import android.provider.Settings;

import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.HttpURLConnection;
import java.net.URL;
import java.security.MessageDigest;
import java.util.HashSet;
import java.util.Locale;
import java.util.Set;

final class Updates {
    static volatile boolean downloading;
    static volatile boolean cancelled;
    static volatile String status = "";
    static volatile String readyVersion = "";

    static boolean trustedAsset(String url) {
        try {
            URL u = new URL(url);
            return u.getProtocol().equals("https") && u.getHost().equalsIgnoreCase("github.com")
                && u.getPath().startsWith("/NitroXander/Net-Monitor/releases/download/");
        } catch (Exception e) {
            return false;
        }
    }

    private static HttpURLConnection open(String address) throws IOException {
        URL url = new URL(address);
        for (int redirects = 0; redirects < 6; redirects++) {
            if (!url.getProtocol().equals("https")) throw new IOException("Update downloads require HTTPS.");
            String host = url.getHost().toLowerCase(Locale.ROOT);
            if (!host.equals("github.com") && !host.endsWith(".githubusercontent.com"))
                throw new IOException("Unexpected update download host.");
            HttpURLConnection c = (HttpURLConnection) url.openConnection();
            c.setInstanceFollowRedirects(false);
            c.setConnectTimeout(15000);
            c.setReadTimeout(30000);
            c.setRequestProperty("User-Agent", "NetMonitor-Android");
            int code;
            try {
                code = c.getResponseCode();
            } catch (IOException e) {
                c.disconnect();
                throw e;
            }
            if (code == 301 || code == 302 || code == 303 || code == 307 || code == 308) {
                String location = c.getHeaderField("Location");
                c.disconnect();
                if (location == null) throw new IOException("Invalid update redirect.");
                url = new URL(url, location);
                continue;
            }
            if (code != 200) {
                c.disconnect();
                throw new IOException("Download failed: HTTP " + code + ".");
            }
            return c;
        }
        throw new IOException("Too many update redirects.");
    }

    static File file(Context c) {
        return new File(c.getFilesDir(), "update.apk");
    }

    static boolean ready(Context c, Background.Update u) {
        if (u == null || !u.available || !file(c).isFile()) return false;
        return u.version.equals(Store.get(c).prefs.getString("downloadedUpdate", ""));
    }

    static synchronized void download(Context context, Background.Update u) {
        if (downloading || u == null || !u.available || !trustedAsset(u.apkUrl)) return;
        downloading = true;
        cancelled = false;
        status = "Downloading update…";
        Context c = context.getApplicationContext();
        new Thread(() -> {
            File temp = new File(c.getFilesDir(), "update.apk.part");
            HttpURLConnection connection = null;
            try {
                String expected = u.digest;
                if (!u.checksumsUrl.isEmpty()) {
                    HttpURLConnection sums = open(u.checksumsUrl);
                    try (InputStream in = sums.getInputStream()) {
                        ByteArrayOutputStream out = new ByteArrayOutputStream();
                        byte[] b = new byte[4096];
                        int n;
                        while ((n = in.read(b)) != -1) {
                            out.write(b, 0, n);
                            if (out.size() > 1024 * 1024) throw new IOException("Checksum file is too large.");
                        }
                        String found = "";
                        for (String line : out.toString("UTF-8").split("\n")) {
                            String[] parts = line.trim().split("\\s+", 2);
                            if (parts.length == 2) {
                                String name = parts[1].startsWith("*") ? parts[1].substring(1) : parts[1];
                                if (name.equals(u.apkName)) found = parts[0];
                            }
                        }
                        if (found.isEmpty()) throw new IOException("The release checksum does not list the Android APK.");
                        if (!expected.isEmpty() && !expected.equalsIgnoreCase(found))
                            throw new IOException("The release checksums do not match.");
                        expected = found;
                    } finally {
                        sums.disconnect();
                    }
                }
                if (!expected.matches("[0-9a-fA-F]{64}"))
                    throw new IOException("This release does not provide a SHA-256 checksum for the Android APK.");

                Store s = Store.get(c);
                s.prefs.edit().remove("downloadedUpdate").apply();
                connection = open(u.apkUrl);
                MessageDigest digest = MessageDigest.getInstance("SHA-256");
                long total = 0;
                try (InputStream in = connection.getInputStream(); OutputStream out = new FileOutputStream(temp)) {
                    byte[] b = new byte[65536];
                    int n;
                    while ((n = in.read(b)) != -1) {
                        if (cancelled) throw new IOException("Download cancelled.");
                        total += n;
                        if (total > 200L * 1024 * 1024) throw new IOException("The update is too large.");
                        out.write(b, 0, n);
                        digest.update(b, 0, n);
                        status = u.size > 0 ? "Downloading update… " + Math.min(100, total * 100 / u.size) + "%"
                            : "Downloading update… " + Store.size(total);
                    }
                }
                if (u.size > 0 && total != u.size) throw new IOException("The update download is incomplete.");
                if (!hex(digest.digest()).equalsIgnoreCase(expected))
                    throw new IOException("The downloaded update failed SHA-256 verification.");
                verifyPackage(c, temp);
                File target = file(c);
                if (target.exists() && !target.delete()) throw new IOException("Could not replace the previous download.");
                if (!temp.renameTo(target)) throw new IOException("Could not save the update.");
                s.prefs.edit().putString("downloadedUpdate", u.version).putString("downloadedDigest", expected).apply();
                readyVersion = u.version;
                status = "Update downloaded and verified. Tap Install update to continue.";
            } catch (Exception e) {
                status = cancelled ? "Download cancelled." : "Could not download update: " + e.getMessage();
            } finally {
                if (connection != null) connection.disconnect();
                if (temp.exists()) temp.delete();
                downloading = false;
            }
        }, "NetMonitor update").start();
    }

    private static String hex(byte[] bytes) {
        StringBuilder s = new StringBuilder();
        for (byte b : bytes) s.append(String.format(Locale.US, "%02x", b & 255));
        return s.toString();
    }

    private static void verifyPackage(Context c, File apk) throws IOException {
        PackageManager pm = c.getPackageManager();
        PackageInfo next = pm.getPackageArchiveInfo(apk.getAbsolutePath(), PackageManager.GET_SIGNING_CERTIFICATES);
        if (next == null || !c.getPackageName().equals(next.packageName))
            throw new IOException("The downloaded file is not a NetMonitor Android package.");
        try {
            PackageInfo current = pm.getPackageInfo(c.getPackageName(), PackageManager.GET_SIGNING_CERTIFICATES);
            if (next.getLongVersionCode() <= current.getLongVersionCode())
                throw new IOException("The downloaded package is not newer than the installed version.");
            if (next.signingInfo == null || current.signingInfo == null)
                throw new IOException("The update signature could not be verified.");
            Set<String> installed = signatures(current.signingInfo.getApkContentsSigners());
            Set<String> incoming = signatures(next.signingInfo.getApkContentsSigners());
            if (!installed.equals(incoming)) {
                boolean rotated = false;
                if (!next.signingInfo.hasMultipleSigners() && !current.signingInfo.hasMultipleSigners()) {
                    Set<String> history = signatures(next.signingInfo.getSigningCertificateHistory());
                    rotated = history.containsAll(installed) && !installed.isEmpty();
                }
                if (!rotated)
                    throw new IOException("The update is signed with a different key. Debug and release builds cannot update each other.");
            }
        } catch (PackageManager.NameNotFoundException e) {
            throw new IOException(e);
        }
    }

    private static Set<String> signatures(Signature[] signatures) {
        Set<String> result = new HashSet<>();
        if (signatures != null) for (Signature s : signatures) result.add(s.toCharsString());
        return result;
    }

    static void install(Activity activity, Background.Update u) {
        if (!ready(activity, u)) {
            status = "Download the update before installing it.";
            return;
        }
        if (!activity.getPackageManager().canRequestPackageInstalls()) {
            status = "Allow NetMonitor to install updates, then return and tap Install update again.";
            activity.startActivity(new Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES,
                Uri.parse("package:" + activity.getPackageName())));
            return;
        }
        Context c = activity.getApplicationContext();
        status = "Preparing installation…";
        new Thread(() -> {
            PackageInstaller installer = c.getPackageManager().getPackageInstaller();
            int id = -1;
            try {
                File apk = file(c);
                verifyPackage(c, apk);
                PackageInstaller.SessionParams params =
                    new PackageInstaller.SessionParams(PackageInstaller.SessionParams.MODE_FULL_INSTALL);
                params.setAppPackageName(c.getPackageName());
                params.setSize(apk.length());
                id = installer.createSession(params);
                try (PackageInstaller.Session session = installer.openSession(id)) {
                    MessageDigest digest = MessageDigest.getInstance("SHA-256");
                    try (InputStream in = new FileInputStream(apk);
                         OutputStream out = session.openWrite("base.apk", 0, apk.length())) {
                        byte[] b = new byte[65536];
                        int n;
                        while ((n = in.read(b)) != -1) {
                            out.write(b, 0, n);
                            digest.update(b, 0, n);
                        }
                        session.fsync(out);
                    }
                    String expected = Store.get(c).prefs.getString("downloadedDigest", "");
                    if (!hex(digest.digest()).equalsIgnoreCase(expected))
                        throw new IOException("The saved update failed SHA-256 verification.");
                    Intent callback = new Intent(c, UpdateReceiver.class);
                    int flags = PendingIntent.FLAG_UPDATE_CURRENT;
                    if (Build.VERSION.SDK_INT >= 31) flags |= PendingIntent.FLAG_MUTABLE;
                    PendingIntent pending = PendingIntent.getBroadcast(c, id, callback, flags);
                    session.commit(pending.getIntentSender());
                }
            } catch (Exception e) {
                if (id >= 0) {
                    try { installer.abandonSession(id); } catch (RuntimeException ignored) { }
                }
                status = "Could not install update: " + e.getMessage();
            }
        }, "NetMonitor install").start();
    }
}
