package org.netmonitor.android;

import android.content.Context;
import android.graphics.Canvas;
import android.graphics.Color;
import android.graphics.Paint;
import android.graphics.Path;
import android.view.MotionEvent;
import android.view.View;
import android.widget.Toast;

import java.io.BufferedReader;
import java.io.InputStreamReader;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.List;
import java.util.Map;

final class Charts {
    static final class Traffic extends View {
        private Store.Report report;
        private final Paint paint = new Paint(Paint.ANTI_ALIAS_FLAG);
        private final boolean dark;
        private boolean live;
        private int selected = -1;

        Traffic(Context c, boolean dark) {
            super(c);
            this.dark = dark;
            setContentDescription("Traffic graph. Touch to inspect values.");
        }

        void set(Store.Report r) {
            report = r;
            invalidate();
        }

        void setLive(boolean value) { live = value; }

        private String format(double v) {
            Store store = Store.get(getContext());
            if (live && store.prefs.getBoolean("bits", false)) {
                double bits = v * 8;
                String[] units = {"bps", "kbps", "Mbps", "Gbps"};
                int i = 0;
                while (bits >= 1000 && i < units.length - 1) { bits /= 1000; i++; }
                return String.format(java.util.Locale.US, "%.1f %s", bits, units[i]);
            }
            return Store.size(v) + (live ? "/s" : "");
        }

        @Override protected void onDraw(Canvas canvas) {
            super.onDraw(canvas);
            float density = getResources().getDisplayMetrics().density;
            float left = (live ? 68 : 52) * density, top = 12 * density;
            float right = getWidth() - 6 * density, bottom = getHeight() - 24 * density;
            if (right <= left || bottom <= top) return;
            long max = 0;
            if (report != null) {
                for (int i = 0; i < report.in.length; i++) max = Math.max(max, Math.max(report.in[i], report.out[i]));
            }
            long scale = Math.max(4, max);
            paint.setTextSize(10 * density);
            for (int i = 0; i <= 4; i++) {
                float y = top + (bottom - top) * i / 4;
                paint.setStyle(Paint.Style.STROKE);
                paint.setStrokeWidth(density);
                paint.setColor(dark ? 0xff30364f : 0xffdce3ed);
                canvas.drawLine(left, y, right, y, paint);
                paint.setStyle(Paint.Style.FILL);
                paint.setColor(dark ? 0xffa0a8c0 : 0xff5c657a);
                String label = format(scale * (4 - i) / 4.0);
                canvas.drawText(label, 0, y + 3 * density, paint);
            }
            if (report == null || report.in.length == 0) return;
            draw(canvas, report.in, dark ? 0xfff4c430 : 0xffc28d00, left, top, right, bottom, scale);
            draw(canvas, report.out, 0xffe8467c, left, top, right, bottom, scale);
            paint.setStyle(Paint.Style.FILL);
            paint.setColor(dark ? 0xffa0a8c0 : 0xff5c657a);
            paint.setTextSize(10 * density);
            long span = report.to - report.from;
            String pattern = live ? "HH:mm:ss" : span > 2 * 86400000L ? "MMM d" : "HH:mm";
            java.text.SimpleDateFormat f = new java.text.SimpleDateFormat(pattern, java.util.Locale.getDefault());
            String a = f.format(new java.util.Date(report.from));
            String b = f.format(new java.util.Date(report.to));
            canvas.drawText(a, left, getHeight() - 5 * density, paint);
            canvas.drawText(b, right - paint.measureText(b), getHeight() - 5 * density, paint);
            if (max == 0) {
                paint.setTextSize(13 * density);
                String empty = live ? "Waiting for network traffic" : "No traffic in this time range";
                canvas.drawText(empty, (left + right - paint.measureText(empty)) / 2, (top + bottom) / 2, paint);
            }
            if (selected >= 0 && selected < report.in.length) {
                float x = left + (right - left) * selected / Math.max(1, report.in.length - 1);
                paint.setColor(dark ? 0xffe7e9f2 : 0xff2b3445);
                paint.setStrokeWidth(density);
                canvas.drawLine(x, top, x, bottom, paint);
                long time = report.from + span * selected / Math.max(1, report.in.length - 1);
                String label = f.format(new java.util.Date(time)) + "   ↓ " + format(report.in[selected])
                    + "   ↑ " + format(report.out[selected]);
                paint.setTextSize(11 * density);
                float width = paint.measureText(label) + 12 * density;
                float bx = Math.max(left, Math.min(right - width, x - width / 2));
                paint.setColor(dark ? 0xff272c40 : 0xfff1f4f8);
                canvas.drawRoundRect(bx, top, bx + width, top + 26 * density, 6 * density, 6 * density, paint);
                paint.setColor(dark ? 0xffe7e9f2 : 0xff2b3445);
                canvas.drawText(label, bx + 6 * density, top + 17 * density, paint);
            }
        }

        @Override public boolean onTouchEvent(MotionEvent event) {
            if (report == null || report.in.length == 0) return false;
            float density = getResources().getDisplayMetrics().density;
            float left = (live ? 68 : 52) * density;
            float right = getWidth() - 6 * density;
            switch (event.getActionMasked()) {
                case MotionEvent.ACTION_DOWN:
                case MotionEvent.ACTION_MOVE:
                    selected = Math.round((event.getX() - left) / Math.max(1, right - left) * (report.in.length - 1));
                    selected = Math.max(0, Math.min(report.in.length - 1, selected));
                    invalidate();
                    return true;
                case MotionEvent.ACTION_UP:
                    performClick();
                    return true;
                case MotionEvent.ACTION_CANCEL:
                    selected = -1;
                    invalidate();
                    return true;
                default:
                    return true;
            }
        }

        @Override public boolean performClick() {
            super.performClick();
            return true;
        }

        private void draw(Canvas c, long[] values, int color, float l, float t, float r, float b, long max) {
            Path path = new Path();
            float previousX = l, previousY = b;
            for (int i = 0; i < values.length; i++) {
                float x = l + (r - l) * i / Math.max(1, values.length - 1);
                float y = b - (b - t) * values[i] / (float) max;
                if (i == 0) path.moveTo(x, y);
                else {
                    float middle = (previousX + x) / 2;
                    path.cubicTo(middle, previousY, middle, y, x, y);
                }
                previousX = x;
                previousY = y;
            }
            Path fill = new Path(path);
            fill.lineTo(previousX, b);
            fill.lineTo(l, b);
            fill.close();
            paint.setStyle(Paint.Style.FILL);
            paint.setColor((color & 0x00ffffff) | 0x30000000);
            c.drawPath(fill, paint);
            paint.setStyle(Paint.Style.STROKE);
            paint.setStrokeWidth(2 * getResources().getDisplayMetrics().density);
            paint.setColor(color);
            c.drawPath(path, paint);
        }
    }

    static final class Country {
        String code, name;
        double lat, lon;
    }

    private static List<float[]> rings;
    private static Map<String, Country> countries;

    static synchronized void load(Context c) {
        if (rings != null) return;
        List<float[]> r = new ArrayList<>();
        Map<String, Country> m = new HashMap<>();
        try {
            try (BufferedReader reader = new BufferedReader(new InputStreamReader(c.getAssets().open("world.map"), "UTF-8"))) {
                String line;
                while ((line = reader.readLine()) != null) {
                    if (line.isEmpty()) continue;
                    String[] pairs = line.split(" ");
                    float[] points = new float[pairs.length * 2];
                    for (int i = 0; i < pairs.length; i++) {
                        int comma = pairs[i].indexOf(',');
                        points[i * 2] = Float.parseFloat(pairs[i].substring(0, comma));
                        points[i * 2 + 1] = Float.parseFloat(pairs[i].substring(comma + 1));
                    }
                    r.add(points);
                }
            }
            try (BufferedReader reader = new BufferedReader(new InputStreamReader(c.getAssets().open("countries.csv"), "UTF-8"))) {
                String line;
                while ((line = reader.readLine()) != null) {
                    String[] p = line.split(",");
                    if (p.length < 4) continue;
                    Country country = new Country();
                    country.code = p[0];
                    country.lat = Double.parseDouble(p[1]);
                    country.lon = Double.parseDouble(p[2]);
                    country.name = p[3];
                    m.put(country.code, country);
                }
            }
        } catch (Exception e) {
            android.util.Log.w("NetMonitor", "Could not load map", e);
        }
        rings = r;
        countries = m;
    }

    static String country(Context c, String code) {
        load(c);
        if (code == null || code.isEmpty()) return "Unknown";
        if (code.equals("LAN")) return "Local network";
        Country country = countries.get(code);
        return country == null ? code : country.name;
    }

    static final class World extends View {
        private final Paint paint = new Paint(Paint.ANTI_ALIAS_FLAG);
        private final Map<String, Long> data;
        private final boolean dark;
        private final android.view.ScaleGestureDetector scaler;
        private static float zoom = 1, panX, panY;
        private float lastX, lastY, downX, downY;
        private boolean moved;
        private final Country home;

        World(Context c, Map<String, Long> data, boolean dark) {
            super(c);
            load(c);
            this.data = data;
            this.dark = dark;
            String code = Store.get(c).prefs.getString("homeCountry", "");
            home = countries.get(code);
            setContentDescription("World map of connection destinations. Pinch to zoom and drag to pan.");
            scaler = new android.view.ScaleGestureDetector(c, new android.view.ScaleGestureDetector.SimpleOnScaleGestureListener() {
                @Override public boolean onScale(android.view.ScaleGestureDetector detector) {
                    zoomAt(detector.getScaleFactor(), detector.getFocusX(), detector.getFocusY());
                    moved = true;
                    return true;
                }
            });
        }

        void zoomBy(float factor) { zoomAt(factor, getWidth() / 2f, getHeight() / 2f); }

        void reset() {
            zoom = 1;
            panX = panY = 0;
            invalidate();
        }

        private void zoomAt(float factor, float fx, float fy) {
            float next = Math.max(1, Math.min(12, zoom * factor));
            float ratio = next / zoom;
            panX = fx - (fx - panX) * ratio;
            panY = fy - (fy - panY) * ratio;
            zoom = next;
            constrain();
            invalidate();
        }

        private void constrain() {
            panX = Math.max(getWidth() - getWidth() * zoom, Math.min(0, panX));
            panY = Math.max(getHeight() - getHeight() * zoom, Math.min(0, panY));
        }

        private float x(double lon) { return (float) ((lon + 180) / 360 * getWidth()) * zoom + panX; }
        private float y(double lat) { return (float) ((84 - lat) / 142 * getHeight()) * zoom + panY; }

        @Override protected void onSizeChanged(int w, int h, int oldw, int oldh) {
            super.onSizeChanged(w, h, oldw, oldh);
            constrain();
        }

        @Override protected void onDraw(Canvas canvas) {
            canvas.save();
            canvas.clipRect(0, 0, getWidth(), getHeight());
            canvas.drawColor(dark ? 0xff171d2d : 0xffeaf1fa);
            Path path = new Path();
            for (float[] ring : rings) {
                for (int i = 0; i + 1 < ring.length; i += 2) {
                    if (i == 0) path.moveTo(x(ring[i]), y(ring[i + 1]));
                    else path.lineTo(x(ring[i]), y(ring[i + 1]));
                }
                path.close();
            }
            paint.setStyle(Paint.Style.FILL);
            paint.setColor(dark ? 0xff35415b : 0xffc5d3e5);
            canvas.drawPath(path, paint);
            long max = 1;
            for (long v : data.values()) max = Math.max(max, v);
            float d = getResources().getDisplayMetrics().density;
            for (Map.Entry<String, Long> e : data.entrySet()) {
                Country c = countries.get(e.getKey());
                if (c == null) continue;
                float cx = x(c.lon), cy = y(c.lat);
                if (home != null && home != c) {
                    Path line = new Path();
                    float hx = x(home.lon), hy = y(home.lat);
                    line.moveTo(hx, hy);
                    line.quadTo((hx + cx) / 2, Math.min(hy, cy) - 30 * d, cx, cy);
                    paint.setStyle(Paint.Style.STROKE);
                    paint.setStrokeWidth(d);
                    paint.setColor(0x993d9bff);
                    canvas.drawPath(line, paint);
                }
                paint.setStyle(Paint.Style.FILL);
                float radius = (float) (3 + 7 * Math.sqrt(e.getValue() / (double) max)) * d;
                paint.setColor(0x553d9bff);
                canvas.drawCircle(cx, cy, radius * 1.6f, paint);
                paint.setColor(Color.rgb(61, 155, 255));
                canvas.drawCircle(cx, cy, radius, paint);
            }
            if (home != null) {
                paint.setStyle(Paint.Style.FILL);
                paint.setColor(0xff36c98e);
                canvas.drawCircle(x(home.lon), y(home.lat), 5 * d, paint);
            }
            canvas.restore();
        }

        @Override public boolean onTouchEvent(MotionEvent event) {
            scaler.onTouchEvent(event);
            switch (event.getActionMasked()) {
                case MotionEvent.ACTION_DOWN:
                    downX = lastX = event.getX();
                    downY = lastY = event.getY();
                    moved = false;
                    if (zoom > 1) getParent().requestDisallowInterceptTouchEvent(true);
                    return true;
                case MotionEvent.ACTION_POINTER_DOWN:
                    getParent().requestDisallowInterceptTouchEvent(true);
                    moved = true;
                    return true;
                case MotionEvent.ACTION_MOVE:
                    if (zoom > 1 && event.getPointerCount() == 1) {
                        panX += event.getX() - lastX;
                        panY += event.getY() - lastY;
                        constrain();
                        invalidate();
                    }
                    if (Math.hypot(event.getX() - downX, event.getY() - downY) > 10 * getResources().getDisplayMetrics().density)
                        moved = true;
                    lastX = event.getX();
                    lastY = event.getY();
                    return true;
                case MotionEvent.ACTION_POINTER_UP:
                    int index = event.getActionIndex() == 0 ? 1 : 0;
                    if (index < event.getPointerCount()) {
                        lastX = event.getX(index);
                        lastY = event.getY(index);
                    }
                    return true;
                case MotionEvent.ACTION_UP:
                    getParent().requestDisallowInterceptTouchEvent(false);
                    if (!moved) {
                        float best = 30 * getResources().getDisplayMetrics().density;
                        Country found = null;
                        for (String code : data.keySet()) {
                            Country c = countries.get(code);
                            if (c == null) continue;
                            float distance = (float) Math.hypot(x(c.lon) - event.getX(), y(c.lat) - event.getY());
                            if (distance < best) { best = distance; found = c; }
                        }
                        if (found != null)
                            Toast.makeText(getContext(), found.name + ": " + Store.size(data.get(found.code)), Toast.LENGTH_SHORT).show();
                        performClick();
                    }
                    return true;
                case MotionEvent.ACTION_CANCEL:
                    getParent().requestDisallowInterceptTouchEvent(false);
                    return true;
                default:
                    return true;
            }
        }

        @Override public boolean performClick() {
            super.performClick();
            return true;
        }
    }

    static List<Country> countryList(Context c) {
        load(c);
        List<Country> list = new ArrayList<>(countries.values());
        java.util.Collections.sort(list, (a, b) -> a.name.compareToIgnoreCase(b.name));
        return list;
    }

    static final class Icon extends View {
        private final String kind;
        private final Paint paint = new Paint(Paint.ANTI_ALIAS_FLAG);
        private int color;

        Icon(Context c, String kind, int color) {
            super(c);
            this.kind = kind;
            this.color = color;
            setImportantForAccessibility(IMPORTANT_FOR_ACCESSIBILITY_NO);
        }

        void setColor(int color) {
            this.color = color;
            invalidate();
        }

        @Override protected void onDraw(Canvas c) {
            c.save();
            float size = Math.min(getWidth(), getHeight());
            c.translate((getWidth() - size) / 2, (getHeight() - size) / 2);
            c.scale(size / 24f, size / 24f);
            paint.setColor(color);
            paint.setStyle(Paint.Style.STROKE);
            paint.setStrokeWidth(1.8f);
            paint.setStrokeCap(Paint.Cap.ROUND);
            paint.setStrokeJoin(Paint.Join.ROUND);
            Path p = new Path();
            switch (kind) {
                case "Overview":
                    p.moveTo(2, 13); p.lineTo(7, 13); p.lineTo(10, 5);
                    p.lineTo(14, 19); p.lineTo(17, 11); p.lineTo(22, 11);
                    c.drawPath(p, paint);
                    break;
                case "Applications":
                    for (int i = 0; i < 4; i++) {
                        float x = 3 + (i % 2) * 10, y = 3 + (i / 2) * 10;
                        c.drawRoundRect(x, y, x + 7, y + 7, 1.5f, 1.5f, paint);
                    }
                    break;
                case "Connections":
                    c.drawCircle(12, 12, 9, paint);
                    c.drawOval(8, 3, 16, 21, paint);
                    c.drawLine(3, 12, 21, 12, paint);
                    break;
                case "Firewall":
                    p.moveTo(12, 2); p.lineTo(20, 5); p.lineTo(20, 12);
                    p.quadTo(19, 18, 12, 22); p.quadTo(5, 18, 4, 12);
                    p.lineTo(4, 5); p.close();
                    c.drawPath(p, paint);
                    p.reset(); p.moveTo(8, 12); p.lineTo(11, 15); p.lineTo(16, 9);
                    c.drawPath(p, paint);
                    break;
                default:
                    for (int i = 0; i < 3; i++) c.drawCircle(5 + i * 7, 12, 1.3f, paint);
                    break;
            }
            c.restore();
        }
    }
}
