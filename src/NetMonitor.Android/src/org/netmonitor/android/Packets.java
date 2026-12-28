package org.netmonitor.android;

import java.net.InetAddress;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.List;

final class Packets {
    static final int FIN = 1, SYN = 2, RST = 4, PSH = 8, ACK = 16;

    static final class Packet {
        int version, protocol, sourcePort, destinationPort;
        byte[] source, destination;
        int offset, length;
        long sequence, acknowledgment;
        int flags, window;
        byte[] data;

        String key() {
            return protocol + "|" + address(source) + "|" + sourcePort + "|" + address(destination) + "|" + destinationPort;
        }
    }

    static int u16(byte[] b, int o) {
        return ((b[o] & 255) << 8) | (b[o + 1] & 255);
    }

    static long u32(byte[] b, int o) {
        return ((long) u16(b, o) << 16) | u16(b, o + 2);
    }

    static void put16(byte[] b, int o, int v) {
        b[o] = (byte) (v >> 8);
        b[o + 1] = (byte) v;
    }

    static void put32(byte[] b, int o, long v) {
        put16(b, o, (int) (v >> 16));
        put16(b, o + 2, (int) v);
    }

    static long add(long a, long b) { return (a + b) & 0xffffffffL; }

    static int diff(long a, long b) { return (int) (a - b); }

    static String address(byte[] b) {
        try { return InetAddress.getByAddress(b).getHostAddress(); }
        catch (Exception e) { return ""; }
    }

    static Packet parse(byte[] input, int length) {
        if (length < 1) return null;
        byte[] b = Arrays.copyOf(input, length);
        Packet p = new Packet();
        p.data = b;
        p.version = (b[0] >> 4) & 15;
        int end;
        if (p.version == 4) {
            if (length < 20) return null;
            int h = (b[0] & 15) * 4;
            end = u16(b, 2);
            if (h < 20 || end > length || end < h) return null;
            if ((u16(b, 6) & 0x3fff) != 0) return null; // Drop fragmented packets.
            p.protocol = b[9] & 255;
            p.source = Arrays.copyOfRange(b, 12, 16);
            p.destination = Arrays.copyOfRange(b, 16, 20);
            p.offset = h;
        } else if (p.version == 6) {
            if (length < 40) return null;
            end = 40 + u16(b, 4);
            if (end > length) return null;
            p.protocol = b[6] & 255;
            p.source = Arrays.copyOfRange(b, 8, 24);
            p.destination = Arrays.copyOfRange(b, 24, 40);
            p.offset = 40;
            for (int i = 0; i < 8; i++) {
                if (p.protocol == 0 || p.protocol == 43 || p.protocol == 60) {
                    if (p.offset + 2 > end) return null;
                    int next = b[p.offset] & 255;
                    p.offset += ((b[p.offset + 1] & 255) + 1) * 8;
                    p.protocol = next;
                    if (p.offset > end) return null;
                } else break;
            }
        } else return null;

        int o = p.offset;
        if (p.protocol == 6) {
            if (o + 20 > end) return null;
            int h = ((b[o + 12] >> 4) & 15) * 4;
            if (h < 20 || o + h > end) return null;
            p.sourcePort = u16(b, o);
            p.destinationPort = u16(b, o + 2);
            p.sequence = u32(b, o + 4);
            p.acknowledgment = u32(b, o + 8);
            p.flags = b[o + 13] & 255;
            p.window = u16(b, o + 14);
            p.offset = o + h;
            p.length = end - p.offset;
        } else if (p.protocol == 17) {
            if (o + 8 > end) return null;
            int len = u16(b, o + 4);
            if (len < 8 || o + len > end) return null;
            p.sourcePort = u16(b, o);
            p.destinationPort = u16(b, o + 2);
            p.offset = o + 8;
            p.length = len - 8;
        } else return null;
        return p;
    }

    static byte[] reply(Packet original, int flags, long seq, long ack, byte[] payload, int offset, int length) {
        boolean v4 = original.version == 4;
        int ip = v4 ? 20 : 40;
        boolean tcp = original.protocol == 6;
        int transport = tcp ? 20 : 8;
        if (tcp && (flags & SYN) != 0) transport += 4;
        byte[] b = new byte[ip + transport + length];

        if (v4) {
            b[0] = 0x45;
            put16(b, 2, b.length);
            put16(b, 6, 0x4000);
            b[8] = 64;
            b[9] = (byte) original.protocol;
            System.arraycopy(original.destination, 0, b, 12, 4);
            System.arraycopy(original.source, 0, b, 16, 4);
            put16(b, 10, finish(sum(b, 0, 20, 0)));
        } else {
            b[0] = 0x60;
            put16(b, 4, transport + length);
            b[6] = (byte) original.protocol;
            b[7] = 64;
            System.arraycopy(original.destination, 0, b, 8, 16);
            System.arraycopy(original.source, 0, b, 24, 16);
        }

        put16(b, ip, original.destinationPort);
        put16(b, ip + 2, original.sourcePort);
        if (tcp) {
            put32(b, ip + 4, seq);
            put32(b, ip + 8, ack);
            b[ip + 12] = (byte) ((transport / 4) << 4);
            b[ip + 13] = (byte) flags;
            put16(b, ip + 14, 65535);
            if ((flags & SYN) != 0) {
                b[ip + 20] = 2;
                b[ip + 21] = 4;
                put16(b, ip + 22, v4 ? 1460 : 1440);
            }
        } else {
            put16(b, ip + 4, transport + length);
        }
        if (length > 0) System.arraycopy(payload, offset, b, ip + transport, length);

        long s = 0;
        s = sum(original.destination, 0, original.destination.length, s);
        s = sum(original.source, 0, original.source.length, s);
        s += original.protocol;
        s += transport + length;
        s = sum(b, ip, transport + length, s);
        int checksum = finish(s);
        if (!tcp && checksum == 0) checksum = 65535;
        put16(b, ip + (tcp ? 16 : 6), checksum);
        return b;
    }

    private static long sum(byte[] b, int off, int len, long s) {
        for (int i = 0; i < len; i += 2) {
            int v = (b[off + i] & 255) << 8;
            if (i + 1 < len) v |= b[off + i + 1] & 255;
            s += v;
        }
        return s;
    }

    private static int finish(long s) {
        while ((s >> 16) != 0) s = (s & 65535) + (s >> 16);
        return (int) (~s) & 65535;
    }

    static boolean isLocal(InetAddress address) {
        byte[] b = address.getAddress();
        if (b.length == 4) {
            int a = b[0] & 255, c = b[1] & 255;
            return a == 10 || a == 127 || (a == 169 && c == 254) || (a == 172 && c >= 16 && c <= 31)
                || (a == 192 && c == 168) || a >= 224;
        }
        return address.isLoopbackAddress() || address.isLinkLocalAddress() || address.isMulticastAddress()
            || (b[0] & 0xfe) == 0xfc;
    }

    static final class DnsAnswer {
        final String ip, name;
        DnsAnswer(String ip, String name) { this.ip = ip; this.name = name; }
    }

    static List<DnsAnswer> dns(byte[] d, int length) {
        List<DnsAnswer> result = new ArrayList<>();
        try {
            if (length < 12 || (d[2] & 128) == 0) return result;
            int qd = u16(d, 4), an = u16(d, 6);
            if (qd > 16 || an > 128) return result;
            int[] pos = {12};
            String question = "";
            for (int i = 0; i < qd; i++) {
                String n = name(d, length, pos);
                if (i == 0) question = n;
                pos[0] += 4;
            }
            for (int i = 0; i < an; i++) {
                String n = name(d, length, pos);
                if (pos[0] + 10 > length) break;
                int type = u16(d, pos[0]);
                int len = u16(d, pos[0] + 8);
                pos[0] += 10;
                if (pos[0] + len > length) break;
                if ((type == 1 && len == 4) || (type == 28 && len == 16))
                    result.add(new DnsAnswer(address(Arrays.copyOfRange(d, pos[0], pos[0] + len)),
                        question.isEmpty() ? n : question));
                pos[0] += len;
            }
        } catch (RuntimeException ignored) { }
        return result;
    }

    private static String name(byte[] d, int length, int[] pos) {
        StringBuilder s = new StringBuilder();
        int p = pos[0];
        boolean jumped = false;
        for (int steps = 0; steps < 128; steps++) {
            if (p < 0 || p >= length) throw new IllegalArgumentException();
            int len = d[p++] & 255;
            if (len == 0) {
                if (!jumped) pos[0] = p;
                return s.toString();
            }
            if ((len & 0xc0) == 0xc0) {
                if (p >= length) throw new IllegalArgumentException();
                int target = ((len & 63) << 8) | (d[p++] & 255);
                if (!jumped) pos[0] = p;
                jumped = true;
                p = target;
                continue;
            }
            if (len > 63 || p + len > length) throw new IllegalArgumentException();
            if (s.length() > 0) s.append('.');
            for (int i = 0; i < len; i++) {
                char c = (char) (d[p++] & 255);
                s.append(Character.isLetterOrDigit(c) || c == '-' || c == '_' ? c : '?');
            }
        }
        throw new IllegalArgumentException();
    }
}
