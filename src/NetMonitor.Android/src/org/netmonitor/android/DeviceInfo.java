package org.netmonitor.android;

import android.net.ConnectivityManager;
import android.net.Network;
import android.net.NetworkCapabilities;
import android.net.TrafficStats;
import android.os.SystemClock;

import java.net.NetworkInterface;
import java.util.ArrayList;
import java.util.Collections;
import java.util.HashMap;
import java.util.List;
import java.util.Map;

final class DeviceInfo {
    static String transport(NetworkCapabilities c) {
        if (c == null) return "Unknown";
        if (c.hasTransport(NetworkCapabilities.TRANSPORT_VPN)) return "VPN";
        if (c.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)) return "Wi-Fi";
        if (c.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR)) return "Mobile";
        if (c.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET)) return "Ethernet";
        if (c.hasTransport(NetworkCapabilities.TRANSPORT_BLUETOOTH)) return "Bluetooth";
        return "Other";
    }

    static List<Network> physicalNetworks(ConnectivityManager cm) {
        List<Network> result = new ArrayList<>();
        Network active = cm.getActiveNetwork();
        if (active != null) {
            NetworkCapabilities c = cm.getNetworkCapabilities(active);
            if (c != null && !c.hasTransport(NetworkCapabilities.TRANSPORT_VPN)) result.add(active);
        }
        List<Network> others = new ArrayList<>();
        for (Network n : cm.getAllNetworks()) {
            NetworkCapabilities c = cm.getNetworkCapabilities(n);
            if (c != null && !c.hasTransport(NetworkCapabilities.TRANSPORT_VPN) && !result.contains(n)) others.add(n);
        }
        Collections.sort(others, (a, b) -> Integer.compare(priority(cm, b), priority(cm, a)));
        result.addAll(others);
        return result;
    }

    private static int priority(ConnectivityManager cm, Network n) {
        NetworkCapabilities c = cm.getNetworkCapabilities(n);
        if (c == null) return 0;
        int p = 0;
        if (c.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)) p += 10;
        if (c.hasCapability(NetworkCapabilities.NET_CAPABILITY_VALIDATED)) p += 10;
        if (c.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) || c.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET)) p += 2;
        return p;
    }

    static Network underlying(ConnectivityManager cm) {
        for (Network n : physicalNetworks(cm)) {
            NetworkCapabilities c = cm.getNetworkCapabilities(n);
            if (c != null && c.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)) return n;
        }
        return null;
    }

    private static final Map<String, long[]> previous = new HashMap<>();
    private static final List<long[]> samples = new ArrayList<>();
    private static long lastTime;

    // Count physical interfaces only, avoiding double counting when the local VPN is active.
    static synchronized void sample() {
        long now = SystemClock.elapsedRealtime();
        if (lastTime != 0 && now - lastTime < 700) return;
        long rx = 0, tx = 0;
        boolean physical = false;
        Map<String, long[]> current = new HashMap<>();
        try {
            java.util.Enumeration<NetworkInterface> interfaces = android.os.Build.VERSION.SDK_INT >= 31
                ? NetworkInterface.getNetworkInterfaces() : null;
            if (interfaces != null) while (interfaces.hasMoreElements()) {
                NetworkInterface ni = interfaces.nextElement();
                String name = ni.getName();
                if (ni.isLoopback() || name.startsWith("tun") || name.startsWith("ppp")
                    || name.startsWith("ipsec") || name.equals("dummy0") || name.startsWith("ifb")) continue;
                long a = TrafficStats.getRxBytes(name), b = TrafficStats.getTxBytes(name);
                if (a < 0 || b < 0) continue;
                physical = true;
                current.put(name, new long[]{a, b});
            }
        } catch (Exception ignored) { }
        if (!physical) {
            current.put("total", new long[]{Math.max(0, TrafficStats.getTotalRxBytes()), Math.max(0, TrafficStats.getTotalTxBytes())});
        }
        for (Map.Entry<String, long[]> e : current.entrySet()) {
            long[] old = previous.get(e.getKey());
            if (old != null) {
                rx += Math.max(0, e.getValue()[0] - old[0]);
                tx += Math.max(0, e.getValue()[1] - old[1]);
            }
        }
        if (lastTime != 0) {
            long elapsed = now - lastTime;
            if (elapsed > 10000) samples.clear();
            else {
                long wall = System.currentTimeMillis();
                samples.add(new long[]{rx * 1000 / elapsed, tx * 1000 / elapsed, wall});
                while (samples.size() > 60) samples.remove(0);
            }
        }
        previous.clear();
        previous.putAll(current);
        lastTime = now;
    }

    static synchronized Store.Report live() {
        Store.Report r = new Store.Report();
        int count = samples.size();
        r.in = new long[Math.max(2, count)];
        r.out = new long[Math.max(2, count)];
        for (int i = 0; i < count; i++) {
            r.in[i] = samples.get(i)[0];
            r.out[i] = samples.get(i)[1];
        }
        r.to = System.currentTimeMillis();
        r.from = count > 0 ? samples.get(0)[2] : r.to - 1000;
        if (count > 0) {
            r.rx = samples.get(count - 1)[0];
            r.tx = samples.get(count - 1)[1];
        }
        return r;
    }
}
