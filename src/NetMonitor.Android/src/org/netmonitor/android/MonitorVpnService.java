package org.netmonitor.android;

import android.app.PendingIntent;
import android.content.ContentValues;
import android.content.Intent;
import android.database.sqlite.SQLiteDatabase;
import android.net.ConnectivityManager;
import android.net.LinkProperties;
import android.net.Network;
import android.net.NetworkCapabilities;
import android.net.VpnService;
import android.os.ParcelFileDescriptor;
import android.util.Log;

import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.security.SecureRandom;
import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.HashMap;
import java.util.Iterator;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.concurrent.ArrayBlockingQueue;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.ScheduledExecutorService;
import java.util.concurrent.TimeUnit;

public class MonitorVpnService extends VpnService {
    static final String START = "org.netmonitor.android.START_VPN";
    static final String STOP = "org.netmonitor.android.STOP_VPN";
    private static volatile MonitorVpnService instance;
    private volatile Tunnel tunnel;
    private Store store;

    static boolean isRunning() {
        MonitorVpnService s = instance;
        return s != null && s.tunnel != null && s.tunnel.running;
    }

    static boolean hasFailed() {
        MonitorVpnService s = instance;
        return s != null && s.tunnel != null && !s.tunnel.running;
    }

    static void policyChanged() {
        MonitorVpnService s = instance;
        if (s != null && s.tunnel != null) s.tunnel.enforce();
    }

    @Override public int onStartCommand(Intent intent, int flags, int startId) {
        store = Store.get(this);
        instance = this;
        if (intent != null && STOP.equals(intent.getAction())) {
            store.prefs.edit().putBoolean("vpnEnabled", false).apply();
            shutdown();
            stopSelf();
            return START_NOT_STICKY;
        }

        PendingIntent stop = PendingIntent.getService(this, 1,
            new Intent(this, MonitorVpnService.class).setAction(STOP),
            PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE);
        startForeground(10, store.serviceNotification("NetMonitor firewall is active",
            "Local VPN is filtering connections on this device.", stop));

        if (tunnel != null && tunnel.running) return START_STICKY;
        if (intent == null && !store.prefs.getBoolean("vpnEnabled", false)) {
            shutdown();
            stopSelf();
            return START_NOT_STICKY;
        }
        try {
            Builder b = new Builder()
                .setSession("NetMonitor")
                .setMtu(1500)
                .setBlocking(true)
                .setMetered(false)
                .addAddress("10.111.0.2", 32)
                .addRoute("0.0.0.0", 0)
                .addDnsServer("10.111.0.1")
                .addAddress("fd00:111::2", 128)
                .addRoute("::", 0)
                .addDnsServer("fd00:111::1")
                .setConfigureIntent(Store.openIntent(this, "Firewall"));
            // NetMonitor itself performs only user-requested downloads and update checks.
            b.addDisallowedApplication(getPackageName());
            ParcelFileDescriptor fd = b.establish();
            if (fd == null) throw new IOException("VPN permission was not granted.");
            Tunnel previous = tunnel;
            if (previous != null) previous.close();
            store.getWritableDatabase().execSQL(
                "UPDATE connections SET status='Closed' WHERE status IN ('Connecting','Connected','Active')");
            tunnel = new Tunnel(fd);
            tunnel.start();
            store.prefs.edit().putBoolean("vpnEnabled", true).apply();
            return START_STICKY;
        } catch (Exception e) {
            Log.e("NetMonitor", "Could not start VPN", e);
            store.alert("Firewall", "Could not start the local VPN: " + e.getMessage());
            store.prefs.edit().putBoolean("vpnEnabled", false).apply();
            shutdown();
            stopSelf();
            return START_NOT_STICKY;
        }
    }

    @Override public void onRevoke() {
        if (store == null) store = Store.get(this);
        store.prefs.edit().putBoolean("vpnEnabled", false).apply();
        store.alert("Firewall", "Android or another VPN revoked NetMonitor's VPN connection. Firewall protection stopped.");
        shutdown();
        stopSelf();
        super.onRevoke();
    }

    @Override public void onDestroy() {
        shutdown();
        if (instance == this) instance = null;
        super.onDestroy();
    }

    private synchronized void shutdown() {
        Tunnel t = tunnel;
        tunnel = null;
        if (t != null) t.close();
        stopForeground(STOP_FOREGROUND_REMOVE);
    }

    private final class Tunnel {
        final ParcelFileDescriptor fd;
        final FileInputStream input;
        final FileOutputStream output;
        final Object writeLock = new Object();
        final ConcurrentHashMap<String, Session> sessions = new ConcurrentHashMap<>();
        final ConnectivityManager connectivity = getSystemService(ConnectivityManager.class);
        final ScheduledExecutorService timer = Executors.newSingleThreadScheduledExecutor();
        final ExecutorService background = Executors.newSingleThreadExecutor();
        final SecureRandom random = new SecureRandom();
        final Map<String, Long> blockedAlerts = new ConcurrentHashMap<>();
        final Map<String, Pacer> pacers = new ConcurrentHashMap<>();
        volatile boolean running = true;

        Tunnel(ParcelFileDescriptor fd) {
            this.fd = fd;
            input = new FileInputStream(fd.getFileDescriptor());
            output = new FileOutputStream(fd.getFileDescriptor());
        }

        void start() {
            Thread reader = new Thread(this::readLoop, "NetMonitor VPN");
            reader.start();
            timer.scheduleWithFixedDelay(() -> {
                try { maintain(); }
                catch (Exception e) { Log.w("NetMonitor", "VPN maintenance failed", e); }
            }, 1, 1, TimeUnit.SECONDS);
        }

        void readLoop() {
            byte[] buffer = new byte[65535];
            try {
                while (running) {
                    int n = input.read(buffer);
                    if (n < 0) break;
                    if (n == 0) continue;
                    Packets.Packet p = Packets.parse(buffer, n);
                    if (p == null) continue;
                    try { handle(p); }
                    catch (Exception e) { Log.w("NetMonitor", "Packet handling failed", e); }
                }
            } catch (IOException e) {
                if (running) Log.w("NetMonitor", "VPN read failed", e);
            } finally {
                if (running) {
                    // Retain the tunnel so traffic cannot escape if forwarding fails.
                    running = false;
                    timer.shutdownNow();
                    background.shutdownNow();
                    for (Session s : sessions.values()) s.close();
                    sessions.clear();
                    try { flush(); } catch (Exception e) { Log.w("NetMonitor", "Could not save connections", e); }
                    store.alert("Firewall", "The local VPN stopped forwarding traffic unexpectedly. Traffic remains blocked. Restart the firewall or stop it to restore connectivity.");
                    PendingIntent stop = PendingIntent.getService(MonitorVpnService.this, 1,
                        new Intent(MonitorVpnService.this, MonitorVpnService.class).setAction(STOP),
                        PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE);
                    try {
                        getSystemService(android.app.NotificationManager.class).notify(10,
                            store.serviceNotification("NetMonitor firewall needs attention",
                                "Forwarding failed. Restart or stop the firewall.", stop));
                    } catch (SecurityException ignored) { }
                }
            }
        }

        void handle(Packets.Packet p) throws Exception {
            String key = p.key();
            Session s = sessions.get(key);
            if (s != null && !s.closed && p.protocol == 6
                    && (p.flags & Packets.SYN) != 0 && (p.flags & Packets.ACK) == 0
                    && p.sequence != s.original.sequence) {
                // The client reused this local port for a new connection.
                s.close();
                s = null;
            }
            if (s != null && !s.closed) {
                if (!allowed(s)) {
                    s.status = "Blocked";
                    s.reset();
                    return;
                }
                s.receive(p);
                return;
            }

            if (p.protocol == 6 && ((p.flags & Packets.SYN) == 0 || (p.flags & Packets.ACK) != 0)) {
                if ((p.flags & Packets.RST) == 0) {
                    long ack = Packets.add(p.sequence, p.length + ((p.flags & Packets.FIN) != 0 ? 1 : 0));
                    write(Packets.reply(p, Packets.RST | Packets.ACK, p.acknowledgment, ack, null, 0, 0));
                }
                return;
            }

            InetAddress local = InetAddress.getByAddress(p.source);
            InetAddress destination = InetAddress.getByAddress(p.destination);
            int uid = -1;
            try {
                uid = connectivity.getConnectionOwnerUid(p.protocol,
                    new InetSocketAddress(local, p.sourcePort),
                    new InetSocketAddress(destination, p.destinationPort));
            } catch (RuntimeException e) {
                Log.w("NetMonitor", "Could not identify connection owner", e);
            }

            InetAddress actual = destination;
            int actualPort = p.destinationPort;
            boolean virtualDns = Packets.address(p.destination).equals("10.111.0.1")
                || destination.equals(InetAddress.getByName("fd00:111::1"));
            if (virtualDns) {
                // Preserve DNS-over-TLS (853) so Android's private DNS continues to work.
                if (p.destinationPort != 53 && !(p.protocol == 6 && p.destinationPort == 853)) {
                    if (p.protocol == 6)
                        write(Packets.reply(p, Packets.RST | Packets.ACK, 0, Packets.add(p.sequence, 1), null, 0, 0));
                    return;
                }
                actual = dnsServer();
                actualPort = p.destinationPort;
                if (actual == null) {
                    if (p.protocol == 6)
                        write(Packets.reply(p, Packets.RST | Packets.ACK, 0, Packets.add(p.sequence, 1), null, 0, 0));
                    return;
                }
            }

            s = new Session(p, key, uid, actual, actualPort, virtualDns);
            if (!allowed(s)) {
                s.status = "Blocked";
                s.closed = true;
                record(s);
                blocked(s);
                if (p.protocol == 6)
                    write(Packets.reply(p, Packets.RST | Packets.ACK, 0, Packets.add(p.sequence, 1), null, 0, 0));
                return;
            }
            if (sessions.size() >= 256) {
                // Reclaim an idle datagram session or a completed TCP stream before refusing a new connection.
                Session oldest = null;
                long now = System.currentTimeMillis();
                for (Session candidate : sessions.values()) {
                    boolean reclaimable = candidate.original.protocol == 17
                        || candidate.clientFinished || candidate.serverFinished;
                    if (reclaimable && now - candidate.last > 5000
                        && (oldest == null || candidate.last < oldest.last)) oldest = candidate;
                }
                if (oldest != null) oldest.reset();
            }
            if (sessions.size() >= 256) {
                if (p.protocol == 6)
                    write(Packets.reply(p, Packets.RST | Packets.ACK, 0, Packets.add(p.sequence, 1), null, 0, 0));
                return;
            }
            sessions.put(key, s);
            record(s);
            s.start();
            if (p.protocol == 17) s.receive(p);
        }

        boolean allowed(Session s) {
            int rule = store.rule(s.uid);
            if (rule == Store.ALLOW) return true;
            if (rule == Store.BLOCK) return false;
            return Packets.isLocal(s.destination);
        }

        List<InetAddress> dnsServers() {
            List<Network> networks = new ArrayList<>();
            Network active = connectivity.getActiveNetwork();
            if (active != null) networks.add(active);
            List<Network> others = new ArrayList<>(Arrays.asList(connectivity.getAllNetworks()));
            // Prefer validated Wi-Fi/Ethernet over mobile when the active network is the VPN itself.
            Collections.sort(others, (a, b) -> Integer.compare(networkPriority(b), networkPriority(a)));
            networks.addAll(others);
            List<InetAddress> result = new ArrayList<>();
            for (Network n : networks) {
                NetworkCapabilities caps = connectivity.getNetworkCapabilities(n);
                if (caps == null || caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN)
                    || !caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)) continue;
                LinkProperties lp = connectivity.getLinkProperties(n);
                if (lp != null) for (InetAddress dns : lp.getDnsServers())
                    if (!result.contains(dns)) result.add(dns);
            }
            return result;
        }

        int networkPriority(Network n) {
            NetworkCapabilities c = connectivity.getNetworkCapabilities(n);
            if (c == null) return 0;
            int score = c.hasCapability(NetworkCapabilities.NET_CAPABILITY_VALIDATED) ? 10 : 0;
            if (c.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) || c.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET)) score += 2;
            return score;
        }

        InetAddress dnsServer() {
            List<InetAddress> servers = dnsServers();
            return servers.isEmpty() ? null : servers.get(0);
        }

        void blocked(Session s) {
            long now = System.currentTimeMillis();
            String key = String.valueOf(s.uid);
            Long previous = blockedAlerts.get(key);
            if (previous != null && now - previous < 60000) return;
            blockedAlerts.put(key, now);
            if (store.prefs.getBoolean("notifyBlocked", true))
                store.alert("Connection blocked", store.appName(s.uid) + " was blocked from connecting to "
                    + s.remoteText() + ":" + s.original.destinationPort + ".");
        }

        void write(byte[] packet) {
            if (!running) return;
            synchronized (writeLock) {
                try { output.write(packet); }
                catch (IOException e) {
                    if (running) Log.w("NetMonitor", "VPN write failed", e);
                }
            }
        }

        void enforce() {
            for (Session s : sessions.values()) {
                if (!allowed(s)) {
                    s.status = "Blocked";
                    s.reset();
                }
            }
        }

        int ticks;
        long lastPrune;

        void maintain() {
            long now = System.currentTimeMillis();
            for (Session s : sessions.values()) {
                if (s.closed) {
                    sessions.remove(s.key, s);
                    continue;
                }
                long idle = now - s.last;
                long timeout = s.original.protocol == 17 ? (s.destinationPort == 53 ? 15000 : 60000) : 15 * 60000;
                if (s.original.protocol == 6 && (s.clientFinished || s.serverFinished)) timeout = 60000;
                if (idle > timeout || (s.original.protocol == 6 && !s.established && idle > 20000)) {
                    if (s.original.protocol == 6 && s.serverFinished && s.unackedEmpty()) s.close();
                    else s.reset();
                    continue;
                }
                if (!allowed(s)) {
                    s.status = "Blocked";
                    s.reset();
                    continue;
                }
                s.retransmit(now);
                s.retryDns(now);
            }
            if (++ticks % 5 == 0) flush();
            if (ticks % 60 == 0 && running) {
                background.execute(() -> {
                    try {
                        store.sync();
                        store.checkAlerts();
                    } catch (Exception e) { Log.w("NetMonitor", "VPN usage check failed", e); }
                });
            }
            if (ticks % 300 == 0) {
                blockedAlerts.entrySet().removeIf(e -> now - e.getValue() > 60000);
            }
        }

        synchronized void flush() {
            List<Record> dirty = new ArrayList<>();
            synchronized (records) {
                for (Record r : records.values()) {
                    if (r.dirty) {
                        dirty.add(r.copy());
                        r.dirty = false;
                    }
                }
            }
            if (dirty.isEmpty()) return;
            SQLiteDatabase db = store.getWritableDatabase();
            db.beginTransaction();
            try {
                for (Record r : dirty) {
                    ContentValues v = r.values();
                    Record original;
                    synchronized (records) { original = records.get(r.token); }
                    long dbId;
                    synchronized (records) { dbId = original == null ? r.dbId : original.dbId; }
                    if (dbId < 0) {
                        dbId = db.insert("connections", null, v);
                        synchronized (records) {
                            if (original != null) original.dbId = dbId;
                        }
                    } else {
                        db.update("connections", v, "id=?", new String[]{String.valueOf(dbId)});
                    }
                }
                long pruneNow = android.os.SystemClock.elapsedRealtime();
                if (pruneNow - lastPrune >= 30000) {
                    db.execSQL("DELETE FROM connections WHERE id IN (SELECT id FROM connections ORDER BY last DESC LIMIT -1 OFFSET 5000)");
                    lastPrune = pruneNow;
                }
                db.setTransactionSuccessful();
            } finally {
                db.endTransaction();
            }
        }

        void close() {
            running = false;
            timer.shutdownNow();
            background.shutdownNow();
            for (Session s : sessions.values()) s.close();
            sessions.clear();
            try { flush(); } catch (Exception e) { Log.w("NetMonitor", "Could not save connections", e); }
            try { fd.close(); } catch (IOException ignored) { }
        }

        void pace(Session s, boolean download, int bytes) throws InterruptedException {
            long limit = store.limit(s.uid, download);
            if (limit <= 0) return;
            String key = s.uid + ":" + download;
            Pacer pacer = pacers.get(key);
            if (pacer == null) {
                Pacer created = new Pacer();
                Pacer old = pacers.putIfAbsent(key, created);
                pacer = old == null ? created : old;
            }
            long target;
            synchronized (pacer) {
                long now = System.nanoTime();
                long start = Math.max(now, pacer.next);
                pacer.next = start + (long) (bytes * 8_000_000_000.0 / limit);
                target = pacer.next;
            }
            while (running && !s.closed) {
                long delay = target - System.nanoTime();
                if (delay <= 0 || store.limit(s.uid, download) != limit) break;
                TimeUnit.NANOSECONDS.sleep(Math.min(delay, 100_000_000L));
            }
        }

        final class Session {
            final Packets.Packet original;
            final String key;
            final int uid;
            final InetAddress destination;
            final int destinationPort;
            final boolean virtualDns;
            final Object lock = new Object();
            final ArrayDeque<byte[]> outgoing = new ArrayDeque<>();
            final ArrayDeque<Segment> unacked = new ArrayDeque<>();
            volatile boolean closed, established;
            volatile long last = System.currentTimeMillis();
            volatile String status = "Connecting";
            Socket tcp;
            DatagramSocket udp;
            Record record;
            long clientNext, serverNext;
            int clientWindow = 65535;
            boolean clientFinished, serverFinished;
            int queuedBytes;

            Session(Packets.Packet p, String key, int uid, InetAddress destination, int port, boolean virtualDns) {
                this.original = p;
                this.key = key;
                this.uid = uid;
                this.destination = destination;
                this.destinationPort = port;
                this.virtualDns = virtualDns;
                this.clientNext = Packets.add(p.sequence, p.protocol == 6 ? 1 : 0);
                this.serverNext = random.nextInt() & 0xffffffffL;
                this.acknowledged = this.serverNext;
            }

            String remoteText() {
                return virtualDns ? "DNS (" + destination.getHostAddress() + ")" : destination.getHostAddress();
            }

            void start() {
                new Thread(() -> {
                    try {
                        if (original.protocol == 6) startTcp();
                        else startUdp();
                    } catch (Exception e) {
                        if (!closed) {
                            Log.d("NetMonitor", "Connection to " + destination.getHostAddress() + ":" + destinationPort + " failed: " + e);
                            status = "Failed";
                            touch();
                            reset();
                        }
                    }
                }, "NetMonitor connection").start();
            }

            void startTcp() throws Exception {
                Socket socket = new Socket();
                synchronized (lock) {
                    if (closed) { socket.close(); return; }
                    tcp = socket;
                }
                // Binding creates the underlying file descriptor required by VpnService.protect().
                socket.bind(new InetSocketAddress(destination instanceof java.net.Inet6Address
                    ? java.net.Inet6Address.getByAddress(new byte[16]) : InetAddress.getByAddress(new byte[4]), 0));
                if (!protect(socket)) throw new IOException("Could not protect TCP socket");
                if (!allowed(this)) throw new IOException("Connection blocked");
                socket.setTcpNoDelay(true);
                socket.connect(new InetSocketAddress(destination, destinationPort), 10000);
                synchronized (lock) {
                    if (closed) return;
                    sendLocked(Packets.SYN | Packets.ACK, null, 0, 0);
                    established = true;
                    status = "Connected";
                    touch();
                }
                new Thread(this::tcpWriter, "NetMonitor TCP upload").start();

                byte[] buffer = new byte[original.version == 4 ? 1460 : 1440];
                java.io.InputStream in = socket.getInputStream();
                while (!closed) {
                    synchronized (lock) {
                        while (!closed) {
                            long outstanding = Packets.diff(serverNext, acknowledged);
                            int window = Math.min(clientWindow, 65535);
                            if (outstanding < window && unacked.size() < 128) break;
                            lock.wait(1000);
                        }
                    }
                    if (closed) break;
                    int available;
                    synchronized (lock) {
                        available = (int) Math.max(1, Math.min(buffer.length,
                            Math.min(clientWindow, 65535) - Packets.diff(serverNext, acknowledged)));
                    }
                    int n = in.read(buffer, 0, available);
                    if (n < 0) {
                        synchronized (lock) {
                            if (!closed) {
                                sendLocked(Packets.FIN | Packets.ACK, null, 0, 0);
                                serverFinished = true;
                            }
                        }
                        break;
                    }
                    if (n == 0) continue;
                    pace(this, true, n);
                    synchronized (lock) {
                        if (closed) break;
                        if (!allowed(this)) throw new IOException("Connection blocked");
                        sendLocked(Packets.PSH | Packets.ACK, buffer, 0, n);
                        count(n, 0);
                    }
                }
            }

            long acknowledged = 0;

            void tcpWriter() {
                try {
                    java.io.OutputStream out = tcp.getOutputStream();
                    while (!closed) {
                        byte[] data;
                        synchronized (lock) {
                            while (!closed && outgoing.isEmpty()) lock.wait(1000);
                            if (closed) return;
                            data = outgoing.poll();
                            if (data != null) queuedBytes -= data.length;
                        }
                        if (data == null) continue;
                        if (data.length == 0) {
                            tcp.shutdownOutput();
                            return;
                        }
                        pace(this, false, data.length);
                        if (!allowed(this)) { reset(); return; }
                        out.write(data);
                        out.flush();
                    }
                } catch (Exception e) {
                    if (!closed) reset();
                }
            }

            void startUdp() throws Exception {
                DatagramSocket socket = new DatagramSocket();
                synchronized (lock) {
                    if (closed) { socket.close(); return; }
                    udp = socket;
                }
                if (!protect(socket)) throw new IOException("Could not protect UDP socket");
                socket.connect(new InetSocketAddress(destination, destinationPort));
                synchronized (lock) {
                    established = true;
                    status = "Active";
                    lock.notifyAll();
                }
                new Thread(() -> {
                    try {
                        while (!closed) {
                            byte[] data;
                            synchronized (lock) {
                                while (!closed && outgoing.isEmpty()) lock.wait(1000);
                                if (closed) return;
                                data = outgoing.poll();
                                if (data != null) queuedBytes -= data.length;
                            }
                            if (data == null) continue;
                            pace(this, false, data.length);
                            if (!allowed(this)) { reset(); return; }
                            if (virtualDns && data.length >= 2) {
                                synchronized (lock) {
                                    if (pendingDns.size() < 32)
                                        pendingDns.put(Packets.u16(data, 0), new DnsQuery(data));
                                }
                                List<InetAddress> current = dnsServers();
                                if (!current.isEmpty() && !current.contains(socket.getInetAddress()))
                                    socket.connect(new InetSocketAddress(current.get(0), 53));
                            }
                            socket.send(new DatagramPacket(data, data.length));
                        }
                    } catch (Exception e) {
                        if (!closed) close();
                    }
                }, "NetMonitor UDP upload").start();

                byte[] buffer = new byte[65535];
                while (!closed) {
                    DatagramPacket packet = new DatagramPacket(buffer, buffer.length);
                    socket.receive(packet);
                    int n = packet.getLength();
                    if (!allowed(this)) { reset(); return; }
                    if (virtualDns && n >= 2) {
                        synchronized (lock) { pendingDns.remove(Packets.u16(buffer, 0)); }
                    }
                    int max = original.version == 4 ? 1472 : 1452;
                    if (n > max) {
                        if ((virtualDns || destinationPort == 53) && n >= 12) {
                            // Tell the DNS client to retry over TCP when the response exceeds the tunnel MTU.
                            buffer[2] |= 0x02;
                            for (int i = 6; i < 12; i++) buffer[i] = 0;
                            int end = 12;
                            while (end < n && buffer[end] != 0 && (buffer[end] & 0xc0) == 0) end += 1 + (buffer[end] & 255);
                            end += 5;
                            if (end > max || end > n) {
                                Packets.put16(buffer, 4, 0);
                                end = 12;
                            }
                            n = end;
                        } else continue;
                    }
                    if (virtualDns || destinationPort == 53) {
                        for (Packets.DnsAnswer a : Packets.dns(buffer, n)) rememberDns(a.ip, a.name);
                    }
                    pace(this, true, n);
                    write(Packets.reply(original, 0, 0, 0, buffer, 0, n));
                    count(n, 0);
                }
            }

            void receive(Packets.Packet p) {
                synchronized (lock) {
                    if (closed) return;
                    last = System.currentTimeMillis();
                    if (p.protocol == 17) {
                        if (queuedBytes + p.length > 262144) return;
                        outgoing.add(Arrays.copyOfRange(p.data, p.offset, p.offset + p.length));
                        queuedBytes += p.length;
                        count(0, p.length);
                        lock.notifyAll();
                        return;
                    }

                    if ((p.flags & Packets.RST) != 0) {
                        close();
                        return;
                    }
                    if (!established) return; // Duplicate SYN while connecting.
                    if ((p.flags & Packets.SYN) != 0) {
                        // Retransmitted initial SYN: resend the original SYN-ACK if still unacknowledged.
                        Segment first = unacked.peek();
                        if (first != null && (first.flags & Packets.SYN) != 0) write(first.packet);
                        return;
                    }

                    if ((p.flags & Packets.ACK) != 0) {
                        int advance = Packets.diff(p.acknowledgment, acknowledged);
                        int possible = Packets.diff(serverNext, p.acknowledgment);
                        if (advance >= 0 && possible >= 0) {
                            acknowledged = p.acknowledgment;
                            Iterator<Segment> it = unacked.iterator();
                            while (it.hasNext()) {
                                Segment seg = it.next();
                                if (Packets.diff(acknowledged, seg.end) >= 0) it.remove();
                            }
                        }
                        clientWindow = p.window;
                    }

                    boolean reply = false;
                    if (p.length > 0) {
                        int skip = Packets.diff(clientNext, p.sequence);
                        if (skip < 0) {
                            // Out-of-order data: acknowledge the next expected byte.
                            reply = true;
                        } else if (skip < p.length) {
                            int len = p.length - skip;
                            if (queuedBytes + len <= 262144) {
                                outgoing.add(Arrays.copyOfRange(p.data, p.offset + skip, p.offset + p.length));
                                queuedBytes += len;
                                clientNext = Packets.add(clientNext, len);
                                count(0, len);
                            }
                            reply = true;
                        } else reply = true;
                    }

                    if ((p.flags & Packets.FIN) != 0) {
                        long fin = Packets.add(p.sequence, p.length);
                        if (!clientFinished && fin == clientNext) {
                            clientNext = Packets.add(clientNext, 1);
                            clientFinished = true;
                            outgoing.add(new byte[0]);
                        }
                        reply = true;
                    }
                    if (reply) write(Packets.reply(original, Packets.ACK, serverNext, clientNext, null, 0, 0));
                    lock.notifyAll();

                    if (clientFinished && serverFinished && unacked.isEmpty()) close();
                }
            }

            void sendLocked(int flags, byte[] data, int offset, int length) {
                byte[] packet = Packets.reply(original, flags, serverNext, clientNext, data, offset, length);
                int consumed = length + ((flags & Packets.SYN) != 0 ? 1 : 0) + ((flags & Packets.FIN) != 0 ? 1 : 0);
                serverNext = Packets.add(serverNext, consumed);
                unacked.add(new Segment(packet, serverNext, flags));
                write(packet);
            }

            final Map<Integer, DnsQuery> pendingDns = new HashMap<>();

            boolean unackedEmpty() {
                synchronized (lock) { return unacked.isEmpty(); }
            }

            void retryDns(long now) {
                if (!virtualDns || original.protocol != 17) return;
                synchronized (lock) {
                    if (closed || udp == null || pendingDns.isEmpty()) return;
                    Iterator<Map.Entry<Integer, DnsQuery>> it = pendingDns.entrySet().iterator();
                    while (it.hasNext()) {
                        DnsQuery q = it.next().getValue();
                        if (now - q.sent < 2000) continue;
                        if (++q.attempts > 3 || !allowed(this)) {
                            it.remove();
                            continue;
                        }
                        try {
                            List<InetAddress> servers = dnsServers();
                            if (servers.isEmpty()) continue;
                            int current = servers.indexOf(udp.getInetAddress());
                            InetAddress next = servers.get((current + 1) % servers.size());
                            udp.connect(new InetSocketAddress(next, 53));
                            udp.send(new DatagramPacket(q.data, q.data.length));
                            q.sent = now;
                        } catch (IOException e) {
                            Log.d("NetMonitor", "DNS retry failed", e);
                        }
                    }
                }
            }

            void retransmit(long now) {
                synchronized (lock) {
                    if (closed) return;
                    Segment first = unacked.peek();
                    if (first == null) return;
                    if (now - first.sent >= 1000) {
                        if (++first.retries > 10) {
                            reset();
                            return;
                        }
                        first.sent = now;
                        write(first.packet);
                    }
                }
            }

            void count(int rx, int tx) {
                last = System.currentTimeMillis();
                synchronized (records) {
                    if (record != null) {
                        record.rx += rx;
                        record.tx += tx;
                        record.last = last;
                        record.status = status;
                        record.dirty = true;
                    }
                }
            }

            void touch() {
                synchronized (records) {
                    if (record != null) {
                        record.last = System.currentTimeMillis();
                        record.status = status;
                        record.dirty = true;
                    }
                }
            }

            void reset() {
                synchronized (lock) {
                    if (!closed && original.protocol == 6)
                        write(Packets.reply(original, Packets.RST | Packets.ACK, serverNext, clientNext, null, 0, 0));
                    close();
                }
            }

            void close() {
                synchronized (lock) {
                    if (closed) return;
                    closed = true;
                    if (!status.equals("Blocked") && !status.equals("Failed")) status = "Closed";
                    try { if (tcp != null) tcp.close(); } catch (IOException ignored) { }
                    if (udp != null) udp.close();
                    outgoing.clear();
                    unacked.clear();
                    lock.notifyAll();
                }
                sessions.remove(key, this);
                touch();
            }
        }

        void record(Session s) {
            Record r = new Record();
            r.uid = s.uid;
            r.protocol = s.original.protocol == 6 ? "TCP" : "UDP";
            r.remote = s.remoteText();
            r.port = s.original.destinationPort;
            synchronized (dnsNames) {
                String host = dnsNames.get(s.destination.getHostAddress());
                r.host = host == null ? "" : host;
            }
            r.country = Geo.lookup(store, s.destination);
            r.first = r.last = System.currentTimeMillis();
            r.status = s.status;
            r.dirty = true;
            s.record = r;
            synchronized (records) {
                records.put(r.token, r);
                if (records.size() > 1000) {
                    Iterator<Map.Entry<Long, Record>> it = records.entrySet().iterator();
                    while (it.hasNext() && records.size() > 800) {
                        Record old = it.next().getValue();
                        if (!old.dirty) it.remove();
                    }
                }
            }
        }
    }

    private static final class Segment {
        final byte[] packet;
        final long end;
        final int flags;
        long sent = System.currentTimeMillis();
        int retries;
        Segment(byte[] packet, long end, int flags) {
            this.packet = packet;
            this.end = end;
            this.flags = flags;
        }
    }

    private static final class Pacer { long next; }

    private static final class DnsQuery {
        final byte[] data;
        long sent = System.currentTimeMillis();
        int attempts;
        DnsQuery(byte[] data) { this.data = data; }
    }

    static final class Record {
        private static long sequence;
        final long token;
        long dbId = -1;
        int uid, port;
        String protocol = "", remote = "", host = "", country = "", status = "";
        long first, last, rx, tx;
        boolean dirty;

        Record() {
            synchronized (Record.class) { token = ++sequence; }
        }

        Record copy() {
            Record r = new Record(token);
            r.dbId = dbId; r.uid = uid; r.port = port; r.protocol = protocol;
            r.remote = remote; r.host = host; r.country = country; r.status = status;
            r.first = first; r.last = last; r.rx = rx; r.tx = tx;
            return r;
        }

        private Record(long token) { this.token = token; }

        ContentValues values() {
            ContentValues v = new ContentValues();
            v.put("uid", uid);
            v.put("protocol", protocol);
            v.put("remote", remote);
            v.put("port", port);
            v.put("host", host);
            v.put("country", country);
            v.put("first", first);
            v.put("last", last);
            v.put("rx", rx);
            v.put("tx", tx);
            v.put("status", status);
            return v;
        }
    }

    private static final LinkedHashMap<Long, Record> records = new LinkedHashMap<>();
    private static final Map<String, String> dnsNames = Collections.synchronizedMap(
        new LinkedHashMap<String, String>(256, 0.75f, true) {
            @Override protected boolean removeEldestEntry(Map.Entry<String, String> e) { return size() > 2000; }
        });

    private static void rememberDns(String ip, String name) {
        dnsNames.put(ip, name);
    }

    static void flushRecords() {
        MonitorVpnService s = instance;
        if (s != null && s.tunnel != null) s.tunnel.flush();
    }

    static void forgetRecords() {
        synchronized (records) { records.clear(); }
    }
}
