package org.netmonitor.android;

import android.Manifest;
import android.app.Activity;
import android.app.ActivityManager;
import android.app.AlertDialog;
import android.content.Intent;
import android.content.pm.ApplicationInfo;
import android.content.pm.PackageManager;
import android.content.res.Configuration;
import android.database.Cursor;
import android.graphics.Color;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.net.ConnectivityManager;
import android.net.TrafficStats;
import android.net.Uri;
import android.net.VpnService;
import android.os.BatteryManager;
import android.os.Build;
import android.os.Bundle;
import android.os.Environment;
import android.os.Handler;
import android.os.Looper;
import android.os.PowerManager;
import android.os.StatFs;
import android.provider.Settings;
import android.text.InputType;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.view.WindowInsets;
import android.widget.AdapterView;
import android.widget.ArrayAdapter;
import android.widget.Button;
import android.widget.CheckBox;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.ProgressBar;
import android.widget.ScrollView;
import android.widget.Spinner;
import android.widget.Switch;
import android.widget.TextView;
import android.widget.Toast;

import java.io.BufferedReader;
import java.io.FileReader;
import java.io.OutputStream;
import java.nio.charset.StandardCharsets;
import java.text.SimpleDateFormat;
import java.util.ArrayList;
import java.util.Calendar;
import java.util.Collections;
import java.util.HashMap;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

public class MainActivity extends Activity {
    private static final int VPN_REQUEST = 10, EXPORT_REQUEST = 11, NOTIFICATION_REQUEST = 12, LOCATION_REQUEST = 13;
    private static final String[] PAGES = {"Overview", "Applications", "Connections", "Map", "Firewall", "Data plan", "Alerts", "Network", "Hardware", "Settings", "More"};
    private static final String[] TABS = {"Overview", "Applications", "Connections", "Firewall", "More"};
    private static final String[] RANGES = {"Last 5 minutes", "Last hour", "Last 3 hours", "Last 24 hours", "Last 7 days", "Last 30 days", "Today", "This week", "This month", "Custom range"};

    private Store store;
    private final Handler main = new Handler(Looper.getMainLooper());
    private final ExecutorService worker = Executors.newSingleThreadExecutor();
    private String page = "Overview";
    private int range = 3;
    private int network = Store.ALL_NETWORKS;
    private Integer appFilter;
    private long customFrom, customTo;
    private boolean dark, resumed, loading, showSystem;
    private String search = "";
    private LinearLayout content;
    private ScrollView scroll;
    private Store.Report report;
    private List<MonitorVpnService.Record> connections = new ArrayList<>();
    private long lastRx, lastTx, lastSample;
    private double downRate, upRate;
    private TextView liveText;
    private String exportData = "";
    private Background.Update update;
    private int generation;
    private int visibleConnections = 50;
    private Charts.Traffic liveChart;
    private TextView liveDownload, liveUpload;
    private String renderedPage = "";
    private String connectionFilter = "All";
    private String alertFilter = "All";
    private final ExecutorService networkWorker = Executors.newSingleThreadExecutor();
    private boolean updateDialogShowing;
    private TextView updateStatusView;
    private String lastUpdateStatus = "";

    private final Runnable ticker = new Runnable() {
        @Override public void run() {
            if (!resumed) return;
            sampleLive();
            main.postDelayed(this, 1000);
        }
    };
    private int tickCount;

    @Override protected void onCreate(Bundle savedInstanceState) {
        store = Store.get(this);
        dark = isDark();
        setTheme(dark ? R.style.AppTheme : R.style.LightTheme);
        super.onCreate(savedInstanceState);
        customTo = System.currentTimeMillis();
        customFrom = customTo - 86400000L;
        readPage(getIntent());
        if (savedInstanceState != null) {
            page = savedInstanceState.getString("page", page);
            range = savedInstanceState.getInt("range", range);
            network = savedInstanceState.getInt("network", network);
            if (savedInstanceState.containsKey("appFilter")) appFilter = savedInstanceState.getInt("appFilter");
            customFrom = savedInstanceState.getLong("customFrom", customFrom);
            customTo = savedInstanceState.getLong("customTo", customTo);
            search = savedInstanceState.getString("search", "");
            showSystem = savedInstanceState.getBoolean("showSystem", false);
            String exported = savedInstanceState.getString("exportData");
            if (exported != null) exportData = exported;
        }
        update = Background.savedUpdate(this);
        if (update.message.isEmpty()) update = null;
        Background.schedule(this);
        build();
        if (Build.VERSION.SDK_INT >= 33) {
            getOnBackInvokedDispatcher().registerOnBackInvokedCallback(
                android.window.OnBackInvokedDispatcher.PRIORITY_DEFAULT, this::goBack);
        }
    }

    @Override protected void onSaveInstanceState(Bundle out) {
        super.onSaveInstanceState(out);
        out.putString("page", page);
        out.putInt("range", range);
        out.putInt("network", network);
        if (appFilter != null) out.putInt("appFilter", appFilter);
        out.putLong("customFrom", customFrom);
        out.putLong("customTo", customTo);
        out.putString("search", search);
        out.putBoolean("showSystem", showSystem);
        if (!exportData.isEmpty()) {
            try {
                java.io.File f = new java.io.File(getCacheDir(), "export.csv");
                try (java.io.FileOutputStream stream = new java.io.FileOutputStream(f)) {
                    stream.write(exportData.getBytes(StandardCharsets.UTF_8));
                }
            } catch (java.io.IOException ignored) { }
        }
    }

    @Override public void onBackPressed() { goBack(); }

    private void goBack() {
        if (page.equals("Map")) navigate("Connections");
        else if (isSecondary(page)) navigate("More");
        else if (!page.equals("Overview")) navigate("Overview");
        else finish();
    }

    private static boolean isSecondary(String p) {
        for (String tab : TABS) if (tab.equals(p)) return false;
        return true;
    }

    @Override protected void onNewIntent(Intent intent) {
        super.onNewIntent(intent);
        setIntent(intent);
        String previous = page;
        readPage(intent);
        if (!previous.equals(page)) search = "";
        navigate(page);
    }

    private void readPage(Intent intent) {
        if (intent == null) return;
        String p = intent.getStringExtra("page");
        if (p != null) for (String candidate : PAGES) if (candidate.equals(p)) page = p;
    }

    private String themeName() {
        String theme = store.prefs.getString("theme", "Dark");
        if (theme.equals("Light")) return "Light glass";
        return theme;
    }

    private boolean isDark() {
        String theme = themeName();
        if (theme.equals("System"))
            return (getResources().getConfiguration().uiMode & Configuration.UI_MODE_NIGHT_MASK) == Configuration.UI_MODE_NIGHT_YES;
        return theme.equals("Dark");
    }

    private boolean glass() { return themeName().equals("Light glass"); }

    @Override protected void onResume() {
        super.onResume();
        resumed = true;
        load();
        main.removeCallbacks(ticker);
        main.post(ticker);
        worker.execute(() -> Background.run(getApplicationContext()));
    }

    @Override protected void onPause() {
        resumed = false;
        main.removeCallbacks(ticker);
        super.onPause();
    }

    @Override protected void onDestroy() {
        worker.shutdown();
        networkWorker.shutdown();
        main.removeCallbacksAndMessages(null);
        super.onDestroy();
    }

    @Override public void onRequestPermissionsResult(int requestCode, String[] permissions, int[] results) {
        super.onRequestPermissionsResult(requestCode, permissions, results);
        if (requestCode == LOCATION_REQUEST) {
            if (checkSelfPermission(Manifest.permission.ACCESS_FINE_LOCATION) != PackageManager.PERMISSION_GRANTED)
                toast("Precise location permission is required by Android to show the Wi-Fi name.");
            if (page.equals("Network")) render();
        } else if (requestCode == NOTIFICATION_REQUEST && pendingTestNotification) {
            pendingTestNotification = false;
            store.alert("Test", "This is a test notification from NetMonitor.");
        }
    }

    private boolean pendingTestNotification;

    @Override public void onConfigurationChanged(Configuration config) {
        super.onConfigurationChanged(config);
        if (dark != isDark()) recreate();
        else {
            build();
            load();
        }
    }

    private int dp(float value) {
        return Math.round(value * getResources().getDisplayMetrics().density);
    }

    private int bg() { return dark ? 0xff161925 : glass() ? 0xffdceeff : 0xffffffff; }
    private int panel() { return dark ? 0xff1e2232 : glass() ? 0xfff0f7ff : 0xffffffff; }
    private int fg() { return dark ? 0xffe7e9f2 : glass() ? 0xff0b2545 : 0xff2b3445; }
    private int muted() { return dark ? 0xffa0a8c0 : glass() ? 0xff3f5d82 : 0xff5c657a; }
    private int accent() { return dark ? 0xff3d9bff : glass() ? 0xff0a6fe0 : 0xff286fc9; }
    private int secondary() { return dark ? 0xff272c40 : glass() ? 0xffdceafa : 0xfff1f4f8; }
    private int selectedColor() { return dark ? 0xff2b3556 : 0xffdcebfc; }
    private int border() { return dark ? 0xff30364f : glass() ? 0xffffffff : 0xffe1e6ee; }
    private int downloadColor() { return dark ? 0xfff4c430 : 0xff946b00; }
    private int uploadColor() { return dark ? 0xffe8467c : 0xffc92e68; }

    private GradientDrawable shape(int color, int radius) {
        GradientDrawable d = new GradientDrawable();
        d.setColor(color);
        d.setCornerRadius(dp(radius));
        return d;
    }

    private LinearLayout navigation;
    private String navigationState = "";

    private void build() {
        Configuration config = getResources().getConfiguration();
        boolean landscape = config.orientation == Configuration.ORIENTATION_LANDSCAPE;
        boolean wide = config.screenWidthDp >= 720 || (landscape && config.screenWidthDp >= 480);
        LinearLayout root = new LinearLayout(this);
        root.setOrientation(wide ? LinearLayout.HORIZONTAL : LinearLayout.VERTICAL);
        if (glass()) {
            root.setBackground(new GradientDrawable(GradientDrawable.Orientation.TL_BR,
                new int[]{0xffc4e4ff, 0xffdceeff, 0xffc6d8ff}));
        } else root.setBackgroundColor(bg());

        android.view.Window window = getWindow();
        window.setStatusBarColor(Color.TRANSPARENT);
        window.setNavigationBarColor(Color.TRANSPARENT);
        if (Build.VERSION.SDK_INT >= 29) {
            window.setNavigationBarContrastEnforced(false);
            window.setStatusBarContrastEnforced(false);
        }
        if (Build.VERSION.SDK_INT >= 28) {
            android.view.WindowManager.LayoutParams attrs = window.getAttributes();
            attrs.layoutInDisplayCutoutMode = android.view.WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES;
            window.setAttributes(attrs);
        }
        if (Build.VERSION.SDK_INT >= 30) {
            window.setDecorFitsSystemWindows(false);
        } else {
            window.getDecorView().setSystemUiVisibility(View.SYSTEM_UI_FLAG_LAYOUT_STABLE
                | View.SYSTEM_UI_FLAG_LAYOUT_FULLSCREEN | View.SYSTEM_UI_FLAG_LAYOUT_HIDE_NAVIGATION);
        }

        root.setOnApplyWindowInsetsListener((v, insets) -> {
            boolean keyboard;
            if (Build.VERSION.SDK_INT >= 30) {
                android.graphics.Insets bars = insets.getInsets(WindowInsets.Type.systemBars()
                    | WindowInsets.Type.displayCutout());
                android.graphics.Insets ime = insets.getInsets(WindowInsets.Type.ime());
                v.setPadding(Math.max(bars.left, ime.left), Math.max(bars.top, ime.top),
                    Math.max(bars.right, ime.right), Math.max(bars.bottom, ime.bottom));
                keyboard = insets.isVisible(WindowInsets.Type.ime());
            } else {
                int left = insets.getSystemWindowInsetLeft(), top = insets.getSystemWindowInsetTop();
                int right = insets.getSystemWindowInsetRight(), bottom = insets.getSystemWindowInsetBottom();
                android.view.DisplayCutout cutout = insets.getDisplayCutout();
                if (cutout != null) {
                    left = Math.max(left, cutout.getSafeInsetLeft());
                    top = Math.max(top, cutout.getSafeInsetTop());
                    right = Math.max(right, cutout.getSafeInsetRight());
                    bottom = Math.max(bottom, cutout.getSafeInsetBottom());
                }
                v.setPadding(left, top, right, bottom);
                keyboard = insets.getSystemWindowInsetBottom() > dp(150);
            }
            if (navigation != null && !wide)
                navigation.setVisibility(keyboard ? View.GONE : View.VISIBLE);
            return insets;
        });

        navigation = new LinearLayout(this);
        navigation.setOrientation(wide ? LinearLayout.VERTICAL : LinearLayout.HORIZONTAL);
        navigation.setBackgroundColor(panel());
        navigation.setPadding(dp(4), dp(4), dp(4), dp(4));
        navigationState = "";

        LinearLayout body = new LinearLayout(this);
        body.setOrientation(LinearLayout.VERTICAL);

        LinearLayout header = horizontal();
        header.setGravity(Gravity.CENTER_VERTICAL);
        header.setPadding(dp(16), dp(landscape ? 2 : 6), dp(8), dp(landscape ? 2 : 6));
        header.setBackgroundColor(panel());
        android.widget.ImageView logo = new android.widget.ImageView(this);
        logo.setImageResource(R.drawable.ic_launcher);
        logo.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        header.addView(logo, new LinearLayout.LayoutParams(dp(30), dp(30)));
        TextView title = text("NetMonitor", 20, true);
        title.setPadding(dp(10), 0, 0, 0);
        header.addView(title, new LinearLayout.LayoutParams(0, -2, 1));
        Button refresh = button("Refresh", () -> {
            store.invalidateApps();
            worker.execute(() -> store.sync(true));
            load();
        });
        refresh.setContentDescription("Refresh data");
        header.addView(refresh, new LinearLayout.LayoutParams(-2, dp(44)));
        body.addView(header, new LinearLayout.LayoutParams(-1, -2));

        scroll = new ScrollView(this);
        scroll.setFillViewport(true);
        scroll.setClipToPadding(true);
        scroll.setVerticalScrollBarEnabled(false);
        android.widget.FrameLayout center = new android.widget.FrameLayout(this);
        content = new LinearLayout(this);
        content.setOrientation(LinearLayout.VERTICAL);
        content.setPadding(dp(14), dp(12), dp(14), dp(24));
        content.setFocusableInTouchMode(true);
        int available = config.screenWidthDp - (wide ? 88 : 0);
        int width = available > 1000 ? dp(1000) : -1;
        center.addView(content, new android.widget.FrameLayout.LayoutParams(width, -2, Gravity.CENTER_HORIZONTAL));
        scroll.addView(center, new ScrollView.LayoutParams(-1, -2));
        body.addView(scroll, new LinearLayout.LayoutParams(-1, 0, 1));

        if (wide) {
            ScrollView rail = new ScrollView(this);
            rail.setFillViewport(true);
            rail.setBackgroundColor(panel());
            rail.setVerticalScrollBarEnabled(false);
            navigation.setGravity(Gravity.CENTER_VERTICAL);
            rail.addView(navigation, new ScrollView.LayoutParams(-1, -2));
            root.addView(rail, new LinearLayout.LayoutParams(dp(88), -1));
            root.addView(body, new LinearLayout.LayoutParams(0, -1, 1));
        } else {
            root.addView(body, new LinearLayout.LayoutParams(-1, 0, 1));
            root.addView(navigation, new LinearLayout.LayoutParams(-1, -2));
        }
        updateNavigation();
        setContentView(root);
        root.requestApplyInsets();

        if (Build.VERSION.SDK_INT >= 30) {
            android.view.WindowInsetsController controller = window.getInsetsController();
            if (controller != null) {
                int mask = android.view.WindowInsetsController.APPEARANCE_LIGHT_STATUS_BARS
                    | android.view.WindowInsetsController.APPEARANCE_LIGHT_NAVIGATION_BARS;
                controller.setSystemBarsAppearance(dark ? 0 : mask, mask);
            }
        } else {
            int flags = window.getDecorView().getSystemUiVisibility();
            int mask = View.SYSTEM_UI_FLAG_LIGHT_STATUS_BAR | View.SYSTEM_UI_FLAG_LIGHT_NAVIGATION_BAR;
            window.getDecorView().setSystemUiVisibility(dark ? flags & ~mask : flags | mask);
        }
    }

    private void updateNavigation() {
        if (navigation == null) return;
        int unread = store.unreadAlerts();
        String state = page + ":" + unread;
        if (state.equals(navigationState)) return;
        navigationState = state;
        navigation.removeAllViews();
        boolean vertical = navigation.getOrientation() == LinearLayout.VERTICAL;
        for (String tab : TABS) {
            boolean selected = page.equals(tab)
                || (tab.equals("Connections") && page.equals("Map"))
                || (tab.equals("More") && isSecondary(page) && !page.equals("Map"));
            LinearLayout item = new LinearLayout(this);
            item.setOrientation(LinearLayout.VERTICAL);
            item.setGravity(Gravity.CENTER);
            item.setMinimumHeight(dp(56));
            item.setPadding(dp(2), dp(4), dp(2), dp(4));
            int color = selected ? accent() : muted();
            Charts.Icon icon = new Charts.Icon(this, tab, color);
            android.widget.FrameLayout iconBox = new android.widget.FrameLayout(this);
            if (selected) iconBox.setBackground(shape(selectedColor(), 16));
            iconBox.addView(icon, new android.widget.FrameLayout.LayoutParams(dp(22), dp(22), Gravity.CENTER));
            item.addView(iconBox, new LinearLayout.LayoutParams(dp(52), dp(28)));
            String label = tab.equals("Applications") ? "Apps" : tab;
            if (tab.equals("More") && unread > 0) label += " (" + Math.min(unread, 99) + ")";
            TextView t = text(label, 11, selected);
            t.setTextColor(color);
            t.setGravity(Gravity.CENTER);
            t.setSingleLine(true);
            t.setEllipsize(android.text.TextUtils.TruncateAt.END);
            item.addView(t, new LinearLayout.LayoutParams(-1, -2));
            item.setContentDescription(tab);
            item.setSelected(selected);
            item.setClickable(true);
            item.setFocusable(true);
            item.setOnClickListener(v -> navigate(tab));
            LinearLayout.LayoutParams lp = vertical ? new LinearLayout.LayoutParams(-1, -2)
                : new LinearLayout.LayoutParams(0, -2, 1);
            if (vertical) lp.bottomMargin = dp(6);
            navigation.addView(item, lp);
        }
    }

    private void navigate(String p) {
        View focused = getCurrentFocus();
        if (focused instanceof EditText) {
            android.view.inputmethod.InputMethodManager imm = getSystemService(android.view.inputmethod.InputMethodManager.class);
            imm.hideSoftInputFromWindow(focused.getWindowToken(), 0);
            focused.clearFocus();
        }
        if (!page.equals(p)) search = "";
        page = p;
        generation++;
        visibleConnections = 50;
        if (scroll == null) build();
        loading = true;
        render();
        scroll.scrollTo(0, 0);
        final ScrollView target = scroll;
        target.post(() -> target.scrollTo(0, 0));
        load();
    }

    private long[] times() {
        long now = System.currentTimeMillis();
        Calendar c = Calendar.getInstance();
        c.setTimeInMillis(Store.dayStart());
        switch (range) {
            case 0: return new long[]{now - 300000L, now};
            case 1: return new long[]{now - 3600000L, now};
            case 2: return new long[]{now - 3 * 3600000L, now};
            case 3: return new long[]{now - 86400000L, now};
            case 4: return new long[]{now - 7 * 86400000L, now};
            case 5: return new long[]{now - 30 * 86400000L, now};
            case 6: return new long[]{c.getTimeInMillis(), now};
            case 7:
                int diff = (c.get(Calendar.DAY_OF_WEEK) + 5) % 7;
                c.add(Calendar.DAY_OF_MONTH, -diff);
                return new long[]{c.getTimeInMillis(), now};
            case 8:
                c.set(Calendar.DAY_OF_MONTH, 1);
                return new long[]{c.getTimeInMillis(), now};
            default: return new long[]{customFrom, customTo};
        }
    }

    private void load() {
        if (isFinishing() || isDestroyed()) return;
        final int gen = ++generation;
        final String requestedPage = page;
        final long[] t = times();
        final int n = network;
        final Integer filter = appFilter;
        loading = true;
        worker.execute(() -> {
            try {
                store.sync();
                MonitorVpnService.flushRecords();
                Store.Report r = store.report(t[0], t[1], n, filter, requestedPage.equals("Overview"));
                List<MonitorVpnService.Record> list = new ArrayList<>();
                if (requestedPage.equals("Connections") || requestedPage.equals("Map")) {
                    String sql = "SELECT uid,protocol,remote,port,host,country,first,last,rx,tx,status FROM connections WHERE last>=? AND first<?";
                    List<String> args = new ArrayList<>();
                    args.add(String.valueOf(t[0]));
                    args.add(String.valueOf(t[1]));
                    if (filter != null) {
                        sql += " AND uid=?";
                        args.add(String.valueOf(filter));
                    }
                    sql += " ORDER BY last DESC LIMIT 1000";
                    try (Cursor c = store.getReadableDatabase().rawQuery(sql, args.toArray(new String[0]))) {
                        while (c.moveToNext()) {
                            MonitorVpnService.Record item = new MonitorVpnService.Record();
                            item.uid = c.getInt(0);
                            item.protocol = c.getString(1);
                            item.remote = c.getString(2);
                            item.port = c.getInt(3);
                            item.host = c.getString(4);
                            item.country = c.getString(5);
                            item.first = c.getLong(6);
                            item.last = c.getLong(7);
                            item.rx = c.getLong(8);
                            item.tx = c.getLong(9);
                            item.status = c.getString(10);
                            if (item.country.isEmpty()) {
                                try {
                                    if (item.remote.startsWith("DNS (")) item.country = "";
                                    else item.country = Geo.lookup(store, android.net.InetAddresses.parseNumericAddress(item.remote));
                                } catch (RuntimeException ignored) { }
                            }
                            list.add(item);
                        }
                    }
                }
                PlanData plan = null;
                if (requestedPage.equals("Data plan")) {
                    plan = new PlanData();
                    plan.day = store.planUsage(Store.dayStart());
                    plan.month = store.planUsage(store.monthStart());
                }
                final PlanData resultPlan = plan;
                main.post(() -> {
                    if (isDestroyed() || gen != generation) return;
                    loading = false;
                    report = r;
                    connections = list;
                    planData = resultPlan;
                    if ((!editing() || !renderedEditor) && !searchFocused()) render();
                    else if (page.equals("Data plan") && planCard != null) fillPlanCard();
                    updateNavigation();
                });
            } catch (Exception e) {
                main.post(() -> {
                    if (isDestroyed() || gen != generation) return;
                    loading = false;
                    toast("Could not load data: " + e.getMessage());
                });
            }
        });
    }

    private static final class PlanData { long day, month; }
    private PlanData planData;
    private boolean renderedEditor;

    private boolean editing() {
        return page.equals("Firewall") || page.equals("Data plan") || page.equals("Settings");
    }

    private boolean searchFocused() {
        View focused = getCurrentFocus();
        return focused instanceof EditText;
    }

    private String speed(double bytes) {
        if (!store.prefs.getBoolean("bits", false)) return Store.size(bytes) + "/s";
        double bits = bytes * 8;
        String[] units = {"bps", "kbps", "Mbps", "Gbps"};
        int i = 0;
        while (bits >= 1000 && i < units.length - 1) { bits /= 1000; i++; }
        return String.format(Locale.US, "%.1f %s", bits, units[i]);
    }

    private void updateLive() {
        Store.Report live = DeviceInfo.live();
        downRate = live.rx;
        upRate = live.tx;
        if (liveDownload != null) liveDownload.setText("↓ " + speed(downRate));
        if (liveUpload != null) liveUpload.setText("↑ " + speed(upRate));
        if (liveChart != null) liveChart.set(live);
    }

    private void sampleLive() {
        DeviceInfo.sample();
        updateLive();
        tickCount++;
        if (tickCount % 15 == 0 && !loading && !searchFocused()
            && (page.equals("Overview") || page.equals("Connections") || page.equals("Alerts") || page.equals("Map")))
            load();
        if (tickCount % 3 == 0 && (page.equals("Hardware") || page.equals("Network"))) render();
        if (page.equals("Settings") && !Updates.status.equals(lastUpdateStatus)) {
            String previous = lastUpdateStatus;
            lastUpdateStatus = Updates.status;
            if (updateStatusView != null) updateStatusView.setText(Updates.status);
            if (previous.startsWith("Downloading") && !Updates.downloading) render();
            else if (previous.equals("Preparing installation…")) render();
        }
        if (tickCount % 3 == 0) {
            updateNavigation();
            showPendingUpdate();
        }
        if (page.equals("Map") && geoWasDownloading != Geo.downloading) {
            geoWasDownloading = Geo.downloading;
            load();
        }
    }

    private boolean geoWasDownloading;

    private void render() {
        if (content == null) return;
        int y = page.equals(renderedPage) ? scroll.getScrollY() : 0;
        renderedPage = page;
        content.removeAllViews();
        liveText = null;
        liveChart = null;
        liveDownload = liveUpload = null;
        updateStatusView = null;
        listContainer = null;
        renderedEditor = editing();
        content.addView(text(page, 26, true));
        updateNavigation();

        if (page.equals("Overview") || page.equals("Applications") || page.equals("Connections") || page.equals("Map"))
            filters();

        if (!store.hasUsageAccess() && (page.equals("Overview") || page.equals("Applications") || page.equals("Data plan"))) {
            LinearLayout card = card();
            card.addView(text("Allow usage access", 17, true));
            card.addView(sub("Android requires Usage Access to show traffic for each application. NetMonitor works without root."));
            card.addView(button("Grant usage access", () -> openUsageAccess()));
        }

        switch (page) {
            case "Overview": overview(); break;
            case "Applications": applications(); break;
            case "Connections": connectionsPage(); break;
            case "Map": map(); break;
            case "Firewall": firewall(); break;
            case "Data plan": dataPlan(); break;
            case "Alerts": alerts(); break;
            case "Hardware": hardware(); break;
            case "Network": networkPage(); break;
            case "More": more(); break;
            case "Settings": settings(); break;
        }
        final ScrollView target = scroll;
        final String rendered = page;
        target.post(() -> {
            if (target == scroll && rendered.equals(page)) target.scrollTo(0, y);
        });
    }

    private void more() {
        String[][] entries = {
            {"Map", "See the countries your applications connect to"},
            {"Data plan", "Set daily and monthly limits and warnings"},
            {"Alerts", "Review network activity and blocked connections"},
            {"Network", "View Wi-Fi, mobile, IP addresses and DNS"},
            {"Hardware", "Monitor memory, CPU, storage and battery"},
            {"Settings", "Themes, permissions, privacy and updates"}
        };
        for (String[] entry : entries) {
            LinearLayout c = card();
            c.setMinimumHeight(dp(64));
            String label = entry[0];
            if (label.equals("Alerts")) {
                int unread = store.unreadAlerts();
                if (unread > 0) label += "  ·  " + unread + " unread";
            }
            LinearLayout row = horizontal();
            row.setGravity(Gravity.CENTER_VERTICAL);
            LinearLayout labels = new LinearLayout(this);
            labels.setOrientation(LinearLayout.VERTICAL);
            labels.addView(text(label, 17, true));
            labels.addView(sub(entry[1]));
            row.addView(labels, new LinearLayout.LayoutParams(0, -2, 1));
            TextView arrow = text("›", 24, false);
            arrow.setTextColor(muted());
            row.addView(arrow);
            c.addView(row);
            c.setOnClickListener(v -> navigate(entry[0]));
        }
    }

    private void filters() {
        if (page.equals("Connections") || page.equals("Map")) {
            content.addView(segments(new String[]{"Connections", "Map"}, page.equals("Map") ? 1 : 0,
                i -> navigate(i == 0 ? "Connections" : "Map")));
        }
        LinearLayout row = horizontal();
        row.setGravity(Gravity.CENTER_VERTICAL);
        row.setPadding(0, dp(8), 0, 0);
        Spinner ranges = spinner(RANGES, range);
        ranges.setContentDescription("Time range");
        onSelect(ranges, i -> {
            if (i == range) return;
            if (i == 9) chooseCustom();
            else {
                range = i;
                load();
            }
        });
        row.addView(ranges, new LinearLayout.LayoutParams(0, dp(48), 1));
        if (!page.equals("Connections") && !page.equals("Map")) {
            String[] networks = {"All networks", "Wi-Fi", "Mobile", "Ethernet"};
            int selected = network == ConnectivityManager.TYPE_WIFI ? 1 : network == ConnectivityManager.TYPE_MOBILE ? 2 :
                network == ConnectivityManager.TYPE_ETHERNET ? 3 : 0;
            Spinner ns = spinner(networks, selected);
            ns.setContentDescription("Network type");
            onSelect(ns, i -> {
                int value = i == 1 ? ConnectivityManager.TYPE_WIFI : i == 2 ? ConnectivityManager.TYPE_MOBILE :
                    i == 3 ? ConnectivityManager.TYPE_ETHERNET : Store.ALL_NETWORKS;
                if (value != network) { network = value; load(); }
            });
            LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(0, dp(48), 1);
            lp.leftMargin = dp(8);
            row.addView(ns, lp);
        }
        content.addView(row);
        if (range == 9) content.addView(button("Custom: " + Store.time(customFrom) + " – " + Store.time(customTo), this::chooseCustom));
        if (appFilter != null) {
            content.addView(button("Application: " + store.appName(appFilter) + "  (show all)", () -> {
                appFilter = null;
                render();
                load();
            }));
        }
    }

    private LinearLayout segments(String[] labels, int selected, Selected action) {
        LinearLayout row = horizontal();
        row.setPadding(0, dp(4), 0, dp(4));
        for (int i = 0; i < labels.length; i++) {
            final int index = i;
            Button b = button(labels[i], () -> action.selected(index));
            b.setTextSize(13);
            b.setPadding(dp(4), 0, dp(4), 0);
            if (i == selected) {
                b.setBackground(ripple(selectedColor(), 10));
                b.setTextColor(accent());
            }
            LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(0, dp(48), 1);
            if (i > 0) lp.leftMargin = dp(6);
            row.addView(b, lp);
        }
        return row;
    }

    private void chooseCustom() {
        Calendar from = Calendar.getInstance();
        from.setTimeInMillis(customFrom);
        Calendar to = Calendar.getInstance();
        to.setTimeInMillis(customTo);
        LinearLayout box = dialogBox();
        Button start = button("From: " + Store.time(from.getTimeInMillis()), () -> {});
        Button end = button("To: " + Store.time(to.getTimeInMillis()), () -> {});
        start.setOnClickListener(v -> pickDate(from, start, "From: "));
        end.setOnClickListener(v -> pickDate(to, end, "To: "));
        box.addView(start);
        box.addView(end);
        new AlertDialog.Builder(this).setTitle("Custom time range").setView(box)
            .setPositiveButton("Apply", (d, w) -> {
                if (to.getTimeInMillis() <= from.getTimeInMillis()) {
                    toast("The end must be after the start.");
                    render();
                    return;
                }
                customFrom = from.getTimeInMillis();
                customTo = to.getTimeInMillis();
                range = 9;
                load();
                render();
            })
            .setNegativeButton("Cancel", (d, w) -> render())
            .show();
    }

    private void pickDate(Calendar cal, Button target, String prefix) {
        new android.app.DatePickerDialog(this, (view, year, month, day) -> {
            cal.set(Calendar.YEAR, year);
            cal.set(Calendar.MONTH, month);
            cal.set(Calendar.DAY_OF_MONTH, day);
            new android.app.TimePickerDialog(this, (tp, hour, minute) -> {
                cal.set(Calendar.HOUR_OF_DAY, hour);
                cal.set(Calendar.MINUTE, minute);
                cal.set(Calendar.SECOND, 0);
                target.setText(prefix + Store.time(cal.getTimeInMillis()));
            }, cal.get(Calendar.HOUR_OF_DAY), cal.get(Calendar.MINUTE), true).show();
        }, cal.get(Calendar.YEAR), cal.get(Calendar.MONTH), cal.get(Calendar.DAY_OF_MONTH)).show();
    }

    private void overview() {
        LinearLayout live = card();
        live.addView(text("Live traffic", 17, true));
        LinearLayout speeds = horizontal();
        LinearLayout d = new LinearLayout(this);
        d.setOrientation(LinearLayout.VERTICAL);
        d.addView(sub("Download"));
        liveDownload = text("↓ " + speed(downRate), 21, true);
        liveDownload.setTextColor(downloadColor());
        d.addView(liveDownload);
        LinearLayout u = new LinearLayout(this);
        u.setOrientation(LinearLayout.VERTICAL);
        u.addView(sub("Upload"));
        liveUpload = text("↑ " + speed(upRate), 21, true);
        liveUpload.setTextColor(uploadColor());
        u.addView(liveUpload);
        speeds.addView(d, new LinearLayout.LayoutParams(0, -2, 1));
        speeds.addView(u, new LinearLayout.LayoutParams(0, -2, 1));
        live.addView(speeds);
        liveChart = new Charts.Traffic(this, dark);
        liveChart.setLive(true);
        liveChart.set(DeviceInfo.live());
        live.addView(liveChart, new LinearLayout.LayoutParams(-1, dp(190)));
        live.addView(sub("Device-wide traffic during the last minute. Touch the graph to inspect a value."));

        if (report == null) {
            LinearLayout c = card();
            c.addView(sub("Loading traffic…"));
            return;
        }
        Store.Report r = report;
        LinearLayout graph = card();
        graph.addView(text("Usage history", 17, true));
        graph.addView(sub(Store.time(r.from) + " – " + Store.time(r.to)));
        LinearLayout totals = horizontal();
        LinearLayout down = new LinearLayout(this);
        down.setOrientation(LinearLayout.VERTICAL);
        TextView dl = text("Downloaded", 13, false);
        dl.setTextColor(downloadColor());
        down.addView(dl);
        down.addView(text(Store.size(r.rx), 24, true));
        LinearLayout up = new LinearLayout(this);
        up.setOrientation(LinearLayout.VERTICAL);
        TextView ul = text("Uploaded", 13, false);
        ul.setTextColor(uploadColor());
        up.addView(ul);
        up.addView(text(Store.size(r.tx), 24, true));
        totals.addView(down, new LinearLayout.LayoutParams(0, -2, 1));
        totals.addView(up, new LinearLayout.LayoutParams(0, -2, 1));
        graph.addView(totals);
        graph.addView(sub("Wi-Fi " + Store.size(r.wifi) + "   ·   Mobile " + Store.size(r.mobile)
            + "   ·   Ethernet " + Store.size(r.ethernet)));
        if (!r.error.isEmpty()) graph.addView(sub(r.error));
        Charts.Traffic chart = new Charts.Traffic(this, dark);
        chart.set(r);
        graph.addView(chart, new LinearLayout.LayoutParams(-1, dp(200)));
        graph.addView(sub("Android stores usage in intervals of up to several hours. Shorter ranges are estimated from those intervals."));

        LinearLayout apps = card();
        apps.addView(text("Top applications", 17, true));
        if (r.apps.isEmpty()) apps.addView(sub("No traffic recorded in this time range."));
        for (int i = 0; i < Math.min(5, r.apps.size()); i++) {
            Store.Usage app = r.apps.get(i);
            apps.addView(usageRow(app, r.rx + r.tx));
        }
        apps.addView(button("View all applications", () -> navigate("Applications")));

        LinearLayout firewall = card();
        boolean active = MonitorVpnService.isRunning();
        TextView state = text(active ? "Firewall active" : MonitorVpnService.hasFailed() ? "Firewall needs attention" : "Firewall off", 17, true);
        state.setTextColor(active ? (dark ? 0xff36c98e : 0xff18794e) : fg());
        firewall.addView(state);
        firewall.addView(sub(active ? "Local VPN is filtering connections on this device." :
            MonitorVpnService.hasFailed() ? "Forwarding failed and traffic is blocked. Restart or stop the firewall." :
            "Usage monitoring continues while the firewall is off."));
        firewall.addView(button("Open firewall", () -> navigate("Firewall")));
    }

    private void searchBox(String hint) {
        EditText input = new EditText(this);
        input.setSingleLine(true);
        input.setHint(hint);
        input.setText(search);
        input.setTextColor(fg());
        input.setHintTextColor(muted());
        input.setTextSize(15);
        input.setMinHeight(dp(48));
        input.setPadding(dp(14), dp(10), dp(14), dp(10));
        GradientDrawable background = shape(panel(), 10);
        background.setStroke(dp(1), border());
        input.setBackground(background);
        input.setImeOptions(android.view.inputmethod.EditorInfo.IME_ACTION_SEARCH);
        input.setOnEditorActionListener((v, action, event) -> {
            android.view.inputmethod.InputMethodManager imm = getSystemService(android.view.inputmethod.InputMethodManager.class);
            imm.hideSoftInputFromWindow(input.getWindowToken(), 0);
            input.clearFocus();
            return true;
        });
        LinearLayout.LayoutParams searchParams = new LinearLayout.LayoutParams(-1, -2);
        searchParams.topMargin = dp(12);
        content.addView(input, searchParams);
        input.addTextChangedListener(new android.text.TextWatcher() {
            public void beforeTextChanged(CharSequence s, int start, int count, int after) {}
            public void onTextChanged(CharSequence s, int start, int before, int count) {}
            public void afterTextChanged(android.text.Editable s) {
                search = s.toString();
                if (listContainer != null) fillSearchList();
            }
        });
        listContainer = new LinearLayout(this);
        listContainer.setOrientation(LinearLayout.VERTICAL);
        content.addView(listContainer);
    }

    private LinearLayout listContainer;

    private void fillSearchList() {
        if (listContainer == null) return;
        listContainer.removeAllViews();
        if (page.equals("Applications")) fillApplications();
        else if (page.equals("Connections")) fillConnections();
        else if (page.equals("Firewall")) fillFirewall();
    }

    private boolean matches(String value) {
        return search.isEmpty() || value.toLowerCase(Locale.ROOT).contains(search.toLowerCase(Locale.ROOT));
    }

    private void applications() {
        searchBox("Search applications");
        fillApplications();
    }

    private final Map<String, android.graphics.drawable.Drawable> icons = new HashMap<>();

    private View appHeader(int uid, String name, String detail) {
        LinearLayout row = horizontal();
        row.setGravity(Gravity.CENTER_VERTICAL);
        row.setMinimumHeight(dp(48));
        android.widget.ImageView icon = new android.widget.ImageView(this);
        String key = store.uidKey(uid);
        android.graphics.drawable.Drawable drawable = icons.get(key);
        if (drawable == null) {
            try { drawable = getPackageManager().getApplicationIcon(key); }
            catch (PackageManager.NameNotFoundException e) { drawable = getPackageManager().getDefaultActivityIcon(); }
            if (icons.size() > 200) icons.clear();
            icons.put(key, drawable);
        }
        icon.setImageDrawable(drawable);
        icon.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        row.addView(icon, new LinearLayout.LayoutParams(dp(36), dp(36)));
        LinearLayout labels = new LinearLayout(this);
        labels.setOrientation(LinearLayout.VERTICAL);
        labels.setPadding(dp(12), 0, 0, 0);
        TextView title = text(name, 16, true);
        title.setMaxLines(2);
        title.setEllipsize(android.text.TextUtils.TruncateAt.END);
        labels.addView(title);
        if (detail != null && !detail.isEmpty()) labels.addView(sub(detail));
        row.addView(labels, new LinearLayout.LayoutParams(0, -2, 1));
        return row;
    }

    private void fillApplications() {
        if (report == null) {
            listContainer.addView(sub("Loading…"));
            return;
        }
        LinearLayout summary = card(listContainer);
        summary.addView(text(Store.size(report.rx + report.tx) + " total", 20, true));
        summary.addView(sub("↓ " + Store.size(report.rx) + "    ↑ " + Store.size(report.tx)
            + "    ·    " + report.apps.size() + " applications"));
        int count = 0;
        for (Store.Usage u : report.apps) {
            if (!matches(u.name + " " + store.uidKey(u.uid))) continue;
            count++;
            LinearLayout c = card(listContainer);
            c.addView(appHeader(u.uid, u.name, "↓ " + Store.size(u.rx) + "    ↑ " + Store.size(u.tx)));
            c.addView(progress(u.rx + u.tx, report.rx + report.tx));
            LinearLayout actions = horizontal();
            addWeighted(actions, button("Connections", () -> { appFilter = u.uid; navigate("Connections"); }));
            addWeighted(actions, button("Firewall", () -> editRule(u.uid)));
            c.addView(actions);
            c.setOnClickListener(v -> {
                appFilter = u.uid;
                navigate("Overview");
            });
        }
        if (count == 0) listContainer.addView(sub("No application traffic in this time range."));
    }

    private void addWeighted(LinearLayout row, View view) {
        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(0, -2, 1);
        lp.topMargin = dp(4);
        if (row.getChildCount() > 0) lp.leftMargin = dp(8);
        row.addView(view, lp);
    }

    private ProgressBar progress(long value, long total) {
        ProgressBar p = new ProgressBar(this, null, android.R.attr.progressBarStyleHorizontal);
        p.setMax(1000);
        p.setProgress(total > 0 ? (int) Math.min(1000, value * 1000.0 / total) : 0);
        p.setProgressTintList(android.content.res.ColorStateList.valueOf(accent()));
        p.setProgressBackgroundTintList(android.content.res.ColorStateList.valueOf(secondary()));
        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(-1, dp(6));
        lp.topMargin = dp(8);
        lp.bottomMargin = dp(6);
        p.setLayoutParams(lp);
        return p;
    }

    private void connectionsPage() {
        if (!MonitorVpnService.isRunning()) {
            LinearLayout c = card();
            c.addView(text("Connection details require the local VPN", 16, true));
            c.addView(sub("Android does not provide per-connection details to ordinary apps. Start the firewall to record connections. Previously recorded connections remain available."));
            c.addView(primary("Start firewall", this::startVpn));
        }
        String[] types = {"All", "Active", "Blocked"};
        content.addView(segments(types, Math.max(0, indexOf(types, connectionFilter)), i -> {
            connectionFilter = types[i];
            visibleConnections = 50;
            render();
        }));
        searchBox("Search connections");
        fillConnections();
    }

    private static boolean activeConnection(MonitorVpnService.Record r) {
        return r.status.equals("Connected") || r.status.equals("Active") || r.status.equals("Connecting");
    }

    private List<MonitorVpnService.Record> filteredConnections() {
        List<MonitorVpnService.Record> result = new ArrayList<>();
        for (MonitorVpnService.Record r : connections) {
            if (connectionFilter.equals("Active") && (!MonitorVpnService.isRunning() || !activeConnection(r))) continue;
            if (connectionFilter.equals("Blocked") && !r.status.equals("Blocked")) continue;
            if (matches(store.appName(r.uid) + " " + r.protocol + " " + r.remote + " " + r.port + " " + r.host + " "
                + r.status + " " + Charts.country(this, r.country)))
                result.add(r);
        }
        return result;
    }

    private static String endpoint(String remote, int port) {
        return (remote.contains(":") && !remote.startsWith("DNS (") ? "[" + remote + "]" : remote) + ":" + port;
    }

    private void fillConnections() {
        List<MonitorVpnService.Record> list = filteredConnections();
        LinearLayout tools = horizontal();
        TextView count = sub(list.size() + (list.size() == 1 ? " connection" : " connections"));
        count.setGravity(Gravity.CENTER_VERTICAL);
        tools.setPadding(0, dp(6), 0, 0);
        tools.addView(count, new LinearLayout.LayoutParams(0, -2, 1));
        tools.setGravity(Gravity.CENTER_VERTICAL);
        tools.addView(button("Export CSV", this::exportConnections), new LinearLayout.LayoutParams(-2, dp(48)));
        listContainer.addView(tools);
        if (list.isEmpty()) listContainer.addView(sub(loading ? "Loading connections…" : "No connections recorded in this time range."));
        for (int i = 0; i < Math.min(visibleConnections, list.size()); i++) {
            MonitorVpnService.Record r = list.get(i);
            LinearLayout c = card(listContainer);
            c.addView(text(r.host.isEmpty() ? endpoint(r.remote, r.port) : r.host, 16, true));
            c.addView(sub(store.appName(r.uid)));
            if (!r.host.isEmpty()) c.addView(text(endpoint(r.remote, r.port), 13, false));
            String status = r.status;
            if (!MonitorVpnService.isRunning() && activeConnection(r)) status = "Closed";
            TextView state = sub(r.protocol + " · " + status + " · " + Charts.country(this, r.country));
            if (status.equals("Blocked")) state.setTextColor(dark ? 0xfff04b4b : 0xffc62828);
            c.addView(state);
            c.addView(sub(Store.time(r.last) + " · ↓ " + Store.size(r.rx) + " · ↑ " + Store.size(r.tx)));
            c.setOnClickListener(v -> connectionDetails(r));
        }
        if (list.size() > visibleConnections) {
            listContainer.addView(button("Show more connections", () -> {
                visibleConnections += 50;
                fillSearchList();
            }));
        }
    }

    private void connectionDetails(MonitorVpnService.Record r) {
        String details = "Application: " + store.appName(r.uid)
            + "\nHost: " + (r.host.isEmpty() ? "Unknown" : r.host)
            + "\nDestination: " + endpoint(r.remote, r.port)
            + "\nProtocol: " + r.protocol
            + "\nCountry: " + Charts.country(this, r.country)
            + "\nStatus: " + r.status
            + "\nFirst seen: " + Store.time(r.first)
            + "\nLast seen: " + Store.time(r.last)
            + "\nDownloaded: " + Store.size(r.rx)
            + "\nUploaded: " + Store.size(r.tx);
        AlertDialog.Builder dialog = new AlertDialog.Builder(this).setTitle("Connection details")
            .setMessage(details).setPositiveButton("Close", null);
        if (r.uid >= 0) dialog.setNeutralButton("Firewall rule", (d, w) -> editRule(r.uid));
        dialog.show();
    }

    private void exportConnections() {
        StringBuilder csv = new StringBuilder("Application,Protocol,Remote address,Port,Host,Country,First seen,Last seen,Downloaded bytes,Uploaded bytes,Status\n");
        for (MonitorVpnService.Record r : filteredConnections()) {
            String[] values = {store.appName(r.uid), r.protocol, r.remote, String.valueOf(r.port), r.host, r.country,
                Store.time(r.first), Store.time(r.last), String.valueOf(r.rx), String.valueOf(r.tx), r.status};
            for (int i = 0; i < values.length; i++) {
                if (i > 0) csv.append(',');
                String v = values[i];
                if (!v.isEmpty() && "=+-@\t\r".indexOf(v.charAt(0)) >= 0) v = "'" + v;
                csv.append('"').append(v.replace("\"", "\"\"")).append('"');
            }
            csv.append('\n');
        }
        exportData = csv.toString();
        try (java.io.FileOutputStream out = new java.io.FileOutputStream(new java.io.File(getCacheDir(), "export.csv"))) {
            out.write(exportData.getBytes(StandardCharsets.UTF_8));
        } catch (java.io.IOException e) {
            toast("Could not prepare export: " + e.getMessage());
            return;
        }
        Intent i = new Intent(Intent.ACTION_CREATE_DOCUMENT);
        i.addCategory(Intent.CATEGORY_OPENABLE);
        i.setType("text/csv");
        i.putExtra(Intent.EXTRA_TITLE, "netmonitor-connections-" + new SimpleDateFormat("yyyyMMdd-HHmmss", Locale.US).format(new java.util.Date()) + ".csv");
        startActivityForResult(i, EXPORT_REQUEST);
    }

    private void map() {
        Map<String, Long> countries = new LinkedHashMap<>();
        Map<String, Integer> counts = new HashMap<>();
        for (MonitorVpnService.Record r : connections) {
            String code = r.country == null ? "" : r.country;
            long value = r.rx + r.tx;
            countries.put(code, countries.getOrDefault(code, 0L) + value);
            counts.put(code, counts.getOrDefault(code, 0) + 1);
        }
        LinearLayout c = card();
        Charts.World world = new Charts.World(this, countries, dark);
        Configuration config = getResources().getConfiguration();
        int height = config.orientation == Configuration.ORIENTATION_LANDSCAPE ? 300 :
            config.screenWidthDp >= 720 ? 420 : 260;
        c.addView(world, new LinearLayout.LayoutParams(-1, dp(height)));
        LinearLayout zoom = horizontal();
        addWeighted(zoom, button("−", () -> world.zoomBy(1 / 1.5f)));
        addWeighted(zoom, button("Reset", world::reset));
        addWeighted(zoom, button("+", () -> world.zoomBy(1.5f)));
        zoom.getChildAt(0).setContentDescription("Zoom out");
        zoom.getChildAt(2).setContentDescription("Zoom in");
        c.addView(zoom);
        c.addView(sub("Pinch to zoom, drag to pan, or tap a destination."));
        geoWasDownloading = Geo.downloading;
        boolean available = Geo.available(store);
        c.addView(sub(Geo.downloading ? "Downloading country database…" :
            available ? "Country database updated " + Store.time(store.prefs.getLong("geoUpdated", 0)) + "." :
            "Download the optional offline country database to show destinations."));
        if (!Geo.error.isEmpty()) c.addView(sub(Geo.error));
        Button download = button(available ? "Update country database" : "Download country database", () -> {
            Geo.download(store);
            toast("Country database download started.");
            render();
        });
        download.setEnabled(!Geo.downloading);
        c.addView(download);
        String home = store.prefs.getString("homeCountry", "");
        c.addView(button(home.isEmpty() ? "Set your country on the map" : "Your country: " + Charts.country(this, home), this::chooseHome));
        c.addView(sub("IP geolocation by DB-IP (db-ip.com), CC BY 4.0. Map data: Natural Earth."));

        LinearLayout list = card();
        list.addView(text("Countries", 17, true));
        List<Map.Entry<String, Long>> entries = new ArrayList<>(countries.entrySet());
        entries.sort((a, b) -> Long.compare(b.getValue(), a.getValue()));
        if (entries.isEmpty()) list.addView(sub("No connection destinations recorded. Start the firewall to collect connection details."));
        long total = 0;
        for (long v : countries.values()) total += v;
        for (Map.Entry<String, Long> e : entries) {
            LinearLayout row = new LinearLayout(this);
            row.setOrientation(LinearLayout.VERTICAL);
            row.setPadding(0, dp(8), 0, dp(8));
            row.addView(text(Charts.country(this, e.getKey()), 15, true));
            int n = counts.getOrDefault(e.getKey(), 0);
            row.addView(sub(Store.size(e.getValue()) + " · " + n + (n == 1 ? " connection" : " connections")));
            row.addView(progress(e.getValue(), total));
            row.setOnClickListener(v -> {
                String name = Charts.country(this, e.getKey());
                navigate("Connections");
                search = name;
                render();
            });
            list.addView(row);
        }
    }

    private void chooseHome() {
        List<Charts.Country> list = Charts.countryList(this);
        String[] names = new String[list.size() + 1];
        names[0] = "Not set";
        int selected = 0;
        String current = store.prefs.getString("homeCountry", "");
        for (int i = 0; i < list.size(); i++) {
            names[i + 1] = list.get(i).name;
            if (list.get(i).code.equals(current)) selected = i + 1;
        }
        new AlertDialog.Builder(this).setTitle("Your country")
            .setSingleChoiceItems(names, selected, (d, which) -> {
                store.prefs.edit().putString("homeCountry", which == 0 ? "" : list.get(which - 1).code).apply();
                d.dismiss();
                render();
            }).setNegativeButton("Cancel", null).show();
    }

    private void startVpn() {
        Intent prepare = VpnService.prepare(this);
        if (prepare != null) startActivityForResult(prepare, VPN_REQUEST);
        else launchVpn();
    }

    private void launchVpn() {
        if (!store.prefs.getBoolean("askedNotifications", false)) {
            store.prefs.edit().putBoolean("askedNotifications", true).apply();
            requestNotifications();
        }
        startForegroundService(new Intent(this, MonitorVpnService.class).setAction(MonitorVpnService.START));
        main.postDelayed(this::render, 700);
    }

    private void stopVpn() {
        startService(new Intent(this, MonitorVpnService.class).setAction(MonitorVpnService.STOP));
        main.postDelayed(this::render, 700);
    }

    private void firewall() {
        LinearLayout c = card();
        boolean running = MonitorVpnService.isRunning();
        boolean failed = MonitorVpnService.hasFailed();
        TextView state = text(running ? "Firewall active" : failed ? "Firewall needs attention" : "Firewall off", 20, true);
        if (running) state.setTextColor(dark ? 0xff36c98e : 0xff18794e);
        c.addView(state);
        c.addView(sub(failed ? "Forwarding failed and traffic is blocked. Start the firewall again or stop it to restore connectivity." :
            "The firewall uses a local VPN. Traffic is forwarded directly from this device without a remote VPN server. Only one VPN can run at a time."));
        if (failed) {
            c.addView(primary("Restart firewall", this::startVpn));
            c.addView(button("Stop firewall", this::stopVpn));
        } else {
            c.addView(primary(running ? "Stop firewall" : "Start firewall", () -> {
                if (running) stopVpn(); else startVpn();
            }));
        }
        c.addView(toggle("Block all applications", store.prefs.getBoolean("blockAll", false), checked -> {
            store.prefs.edit().putBoolean("blockAll", checked).apply();
            MonitorVpnService.policyChanged();
        }));
        c.addView(toggle("Block connections from unidentified applications", store.prefs.getBoolean("blockUnknown", false), checked -> {
            store.prefs.edit().putBoolean("blockUnknown", checked).apply();
            MonitorVpnService.policyChanged();
        }));
        c.addView(button("Advanced firewall settings", () -> {
            new AlertDialog.Builder(this).setTitle("Firewall settings")
                .setItems(new String[]{"Android always-on VPN settings", "View blocked connections"}, (d, which) -> {
                    if (which == 0) openSettings(new Intent(Settings.ACTION_VPN_SETTINGS));
                    else {
                        connectionFilter = "Blocked";
                        navigate("Connections");
                    }
                }).show();
        }));
        c.addView(sub("To prevent traffic when the VPN is stopped, enable Always-on VPN and Block connections without VPN in Android settings."));
        c.addView(toggle("Show system applications", showSystem, checked -> {
            showSystem = checked;
            fillSearchList();
        }));
        searchBox("Search applications");
        fillFirewall();
    }

    private static final class AppEntry {
        String key, name;
        int uid;
        boolean system;
    }

    private void fillFirewall() {
        PackageManager pm = getPackageManager();
        List<AppEntry> apps = new ArrayList<>();
        for (ApplicationInfo info : pm.getInstalledApplications(0)) {
            if (info.packageName.equals(getPackageName())) continue;
            if (pm.checkPermission(Manifest.permission.INTERNET, info.packageName) != PackageManager.PERMISSION_GRANTED) continue;
            AppEntry a = new AppEntry();
            a.key = info.packageName;
            a.name = pm.getApplicationLabel(info).toString();
            a.uid = info.uid;
            a.system = (info.flags & ApplicationInfo.FLAG_SYSTEM) != 0;
            boolean restricted = store.readRule(a.key) != Store.ALLOW
                || store.prefs.getLong("down:" + a.key, 0) > 0 || store.prefs.getLong("up:" + a.key, 0) > 0;
            if (a.system && !showSystem && !restricted) continue;
            if (matches(a.name + " " + a.key)) apps.add(a);
        }
        Collections.sort(apps, (a, b) -> {
            int ar = store.readRule(a.key), br = store.readRule(b.key);
            if ((ar != 0) != (br != 0)) return ar != 0 ? -1 : 1;
            return a.name.compareToIgnoreCase(b.name);
        });
        for (AppEntry a : apps) {
            LinearLayout c = card(listContainer);
            int rule = store.readRule(a.key);
            String label = rule == Store.BLOCK ? "Blocked" : rule == Store.LOCAL ? "Local network only" : "Allowed";
            long expiry = store.prefs.getLong("expiry:" + a.key, 0);
            if (rule != Store.ALLOW && expiry > 0) label += " · until " + Store.time(expiry);
            long down = store.prefs.getLong("down:" + a.key, 0), up = store.prefs.getLong("up:" + a.key, 0);
            if (down > 0) label += " · ↓ " + (down / 1000) + " kbps";
            if (up > 0) label += " · ↑ " + (up / 1000) + " kbps";
            LinearLayout row = horizontal();
            row.setGravity(Gravity.CENTER_VERTICAL);
            row.addView(appHeader(a.uid, a.name, label), new LinearLayout.LayoutParams(0, -2, 1));
            Switch access = new Switch(this);
            access.setChecked(rule != Store.BLOCK);
            access.setMinHeight(dp(48));
            access.setMinimumWidth(dp(48));
            access.setContentDescription("Allow network access for " + a.name);
            styleSwitch(access);
            access.setOnCheckedChangeListener((v, checked) -> {
                store.setRule(a.key, checked ? Store.ALLOW : Store.BLOCK, 0);
                main.post(this::fillSearchList);
            });
            row.addView(access);
            c.addView(row);
            c.setOnClickListener(v -> editRule(a.key, a.name, a.uid));
        }
        if (apps.isEmpty()) listContainer.addView(sub("No applications found."));
        else {
            TextView hint = sub("Tap an application to set local-only access, rate limits, or a temporary rule.");
            hint.setPadding(0, dp(12), 0, 0);
            listContainer.addView(hint);
        }
    }

    private void editRule(int uid) {
        editRule(store.uidKey(uid), store.appName(uid), uid);
    }

    private void editRule(String key, String name, int uid) {
        if (uid == android.os.Process.myUid() || key.equals(getPackageName())) {
            toast("NetMonitor uses its own connection for updates and optional downloads.");
            return;
        }
        if (uid < 0) {
            toast("Use the unidentified applications setting on the Firewall screen.");
            return;
        }
        LinearLayout box = dialogBox();
        Spinner mode = spinner(new String[]{"Allowed", "Blocked", "Local network only"}, store.readRule(key));
        box.addView(mode);
        box.addView(sub("Download limit (kbps, 0 = unlimited)"));
        EditText down = number(String.valueOf(store.prefs.getLong("down:" + key, 0) / 1000));
        box.addView(down);
        box.addView(sub("Upload limit (kbps, 0 = unlimited)"));
        EditText up = number(String.valueOf(store.prefs.getLong("up:" + key, 0) / 1000));
        box.addView(up);
        box.addView(sub("Duration"));
        long existingExpiry = store.prefs.getLong("expiry:" + key, 0);
        boolean temporary = existingExpiry > System.currentTimeMillis();
        String[] durations = temporary
            ? new String[]{"Keep until " + Store.time(existingExpiry), "Permanent", "1 hour", "8 hours", "24 hours"}
            : new String[]{"Permanent", "1 hour", "8 hours", "24 hours"};
        Spinner duration = spinner(durations, 0);
        box.addView(duration);
        String[] shared = getPackageManager().getPackagesForUid(uid);
        if (shared != null && shared.length > 1)
            box.addView(sub("This application shares its Android user ID with other applications. The most restrictive rule applies to all of them."));

        ScrollView container = new ScrollView(this);
        container.addView(box);
        AlertDialog dialog = new AlertDialog.Builder(this).setTitle(name).setView(container)
            .setPositiveButton("Save", null).setNegativeButton("Cancel", null).create();
        dialog.setOnShowListener(d -> dialog.getButton(AlertDialog.BUTTON_POSITIVE).setOnClickListener(v -> {
            try {
                String ds = down.getText().toString().trim(), us = up.getText().toString().trim();
                long dl = ds.isEmpty() ? 0 : Long.parseLong(ds);
                long ul = us.isEmpty() ? 0 : Long.parseLong(us);
                if (dl < 0 || ul < 0 || dl > 1000000000L || ul > 1000000000L
                    || (dl > 0 && dl < 8) || (ul > 0 && ul < 8)) throw new NumberFormatException();
                int selected = duration.getSelectedItemPosition() - (temporary ? 1 : 0);
                long seconds = selected == 1 ? 3600 : selected == 2 ? 28800 : selected == 3 ? 86400 : 0;
                long expiry = selected == -1 ? existingExpiry : seconds == 0 ? 0 : System.currentTimeMillis() + seconds * 1000;
                store.setLimits(key, dl * 1000, ul * 1000);
                store.setRule(key, mode.getSelectedItemPosition(), expiry);
                dialog.dismiss();
                render();
            } catch (NumberFormatException e) {
                toast("Enter 0 for unlimited, or a rate limit of at least 8 kbps.");
            }
        }));
        dialog.show();
    }

    private LinearLayout planCard;

    private void fillPlanCard() {
        LinearLayout c = planCard;
        c.removeAllViews();
        c.addView(text("Today", 16, true));
        if (planData == null) c.addView(sub("Loading…"));
        else {
            planValues(c, planData.day, store.prefs.getLong("dailyLimit", 0));
            c.addView(text("This billing month", 16, true));
            planValues(c, planData.month, store.prefs.getLong("monthlyLimit", 0));
            c.addView(sub("Resets " + Store.time(store.monthReset())));
        }
    }

    private void dataPlan() {
        planCard = card();
        fillPlanCard();

        LinearLayout form = card();
        form.addView(text("Limits", 17, true));
        form.addView(sub("Enter 0 for no limit."));
        form.addView(sub("Unit"));
        boolean useGb = store.prefs.getBoolean("planGb", false);
        Spinner unit = spinner(new String[]{"MB", "GB"}, useGb ? 1 : 0);
        form.addView(unit);
        form.addView(sub("Daily limit"));
        EditText daily = number(planAmount(store.prefs.getLong("dailyLimit", 0), useGb));
        form.addView(daily);
        form.addView(sub("Monthly limit"));
        EditText monthly = number(planAmount(store.prefs.getLong("monthlyLimit", 0), useGb));
        form.addView(monthly);
        onSelect(unit, i -> {
            try {
                double factor = i == 1 ? 1.0 / 1024 : 1024;
                daily.setText(decimal(Double.parseDouble(daily.getText().toString().trim()) * factor));
                monthly.setText(decimal(Double.parseDouble(monthly.getText().toString().trim()) * factor));
            } catch (NumberFormatException ignored) { }
        });
        form.addView(sub("Early warning (%)"));
        EditText warning = number(String.valueOf(store.prefs.getInt("warning", 80)));
        form.addView(warning);
        form.addView(sub("Billing day (1–28)"));
        EditText billing = number(String.valueOf(store.prefs.getInt("billingDay", 1)));
        form.addView(billing);
        CheckBox mobile = check("Count mobile data only", store.prefs.getBoolean("mobileOnly", false));
        CheckBox notify = check("Notify about data limits", store.prefs.getBoolean("notifyPlan", true));
        form.addView(mobile);
        form.addView(notify);
        form.addView(button("Save data plan", () -> {
            try {
                double d = Double.parseDouble(daily.getText().toString().trim());
                double m = Double.parseDouble(monthly.getText().toString().trim());
                int w = Integer.parseInt(warning.getText().toString().trim());
                int b = Integer.parseInt(billing.getText().toString().trim());
                boolean gb = unit.getSelectedItemPosition() == 1;
                double multiplier = 1024.0 * 1024 * (gb ? 1024 : 1);
                if (!Double.isFinite(d) || !Double.isFinite(m) || d < 0 || m < 0
                    || d * multiplier > 1e18 || m * multiplier > 1e18 || w < 1 || w > 99 || b < 1 || b > 28)
                    throw new NumberFormatException();
                store.prefs.edit()
                    .putLong("dailyLimit", (long) (d * multiplier))
                    .putLong("monthlyLimit", (long) (m * multiplier))
                    .putBoolean("planGb", gb)
                    .putInt("warning", w).putInt("billingDay", b)
                    .putBoolean("mobileOnly", mobile.isChecked())
                    .putBoolean("notifyPlan", notify.isChecked()).apply();
                requestNotifications();
                toast("Data plan saved.");
                worker.execute(() -> {
                    store.checkAlerts();
                    main.post(this::load);
                });
            } catch (NumberFormatException e) {
                toast("Enter valid data limits, a warning from 1 to 99, and a billing day from 1 to 28.");
            }
        }));
        form.addView(button("Send test notification", () -> {
            if (Build.VERSION.SDK_INT >= 33 && checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED) {
                pendingTestNotification = true;
                requestNotifications();
            } else store.alert("Test", "This is a test notification from NetMonitor.");
        }));
        form.addView(sub("Background checks run approximately every 15 minutes. Enable continuous monitoring in Settings for more frequent checks."));
    }

    private void planValues(LinearLayout c, long used, long limit) {
        c.addView(text(Store.size(used), 25, true));
        if (limit > 0) {
            ProgressBar bar = new ProgressBar(this, null, android.R.attr.progressBarStyleHorizontal);
            bar.setMax(1000);
            bar.setProgress((int) Math.min(1000, used * 1000.0 / limit));
            c.addView(bar, new LinearLayout.LayoutParams(-1, dp(10)));
            c.addView(sub(used <= limit ? Store.size(limit - used) + " remaining of " + Store.size(limit) :
                "Exceeded " + Store.size(limit) + " by " + Store.size(used - limit)));
        } else c.addView(sub("No limit set"));
    }

    private void alerts() {
        LinearLayout actions = horizontal();
        addWeighted(actions, button("Mark all as read", () -> {
            store.getWritableDatabase().execSQL("UPDATE alerts SET seen=1");
            render();
        }));
        addWeighted(actions, button("Clear alerts", () -> confirm("Clear all alerts?", () -> {
            store.getWritableDatabase().execSQL("DELETE FROM alerts");
            render();
        })));
        content.addView(actions);
        List<Store.Alert> alerts = store.alerts();
        List<String> kinds = new ArrayList<>();
        kinds.add("All");
        kinds.add("Unread");
        for (Store.Alert a : alerts) if (!kinds.contains(a.kind)) kinds.add(a.kind);
        if (!kinds.contains(alertFilter)) alertFilter = "All";
        Spinner filter = spinner(kinds.toArray(new String[0]), kinds.indexOf(alertFilter));
        filter.setContentDescription("Filter alerts");
        onSelect(filter, i -> {
            alertFilter = kinds.get(i);
            render();
        });
        LinearLayout.LayoutParams fp = new LinearLayout.LayoutParams(-1, dp(48));
        fp.topMargin = dp(8);
        content.addView(filter, fp);

        long snooze = store.prefs.getLong("snoozeUntil", 0);
        content.addView(button(snooze > System.currentTimeMillis()
            ? "Notifications snoozed until " + Store.time(snooze) + " · Resume"
            : "Snooze notifications for 1 hour", () -> {
                store.prefs.edit().putLong("snoozeUntil",
                    snooze > System.currentTimeMillis() ? 0 : System.currentTimeMillis() + 3600000L).apply();
                render();
            }));

        int count = 0;
        String day = "";
        SimpleDateFormat dayFormat = new SimpleDateFormat("EEEE, d MMMM yyyy", Locale.getDefault());
        for (Store.Alert a : alerts) {
            if (alertFilter.equals("Unread") && a.seen) continue;
            if (!alertFilter.equals("All") && !alertFilter.equals("Unread") && !alertFilter.equals(a.kind)) continue;
            count++;
            String currentDay = dayFormat.format(new java.util.Date(a.time));
            if (!currentDay.equals(day)) {
                day = currentDay;
                TextView heading = sub(day);
                heading.setPadding(dp(2), dp(16), 0, 0);
                content.addView(heading);
            }
            LinearLayout c = card();
            if (!a.seen) {
                GradientDrawable background = shape(dark ? 0xff2c2a22 : 0xfffff8dc, 14);
                background.setStroke(dp(1), border());
                c.setBackground(background);
            }
            c.addView(text(a.kind + (a.seen ? "" : " · New"), 15, !a.seen));
            c.addView(text(a.message, 14, false));
            c.addView(sub(Store.time(a.time)));
            c.setOnClickListener(v -> {
                store.getWritableDatabase().execSQL("UPDATE alerts SET seen=1 WHERE id=?", new Object[]{a.id});
                render();
            });
        }
        if (count == 0) {
            LinearLayout c = card();
            c.addView(sub(alerts.isEmpty() ? "No alerts." : "No alerts match this filter."));
        }
    }

    private void detail(LinearLayout c, String name, String value) {
        LinearLayout row = horizontal();
        row.setPadding(0, dp(6), 0, dp(6));
        row.addView(sub(name), new LinearLayout.LayoutParams(0, -2, 0.9f));
        TextView v = text(value == null || value.isEmpty() ? "Unavailable" : value, 14, false);
        v.setTextIsSelectable(true);
        row.addView(v, new LinearLayout.LayoutParams(0, -2, 1.3f));
        c.addView(row);
    }

    private void networkPage() {
        ConnectivityManager cm = getSystemService(ConnectivityManager.class);
        android.net.Network active = DeviceInfo.underlying(cm);
        List<android.net.Network> networks = DeviceInfo.physicalNetworks(cm);
        if (networks.isEmpty()) {
            LinearLayout c = card();
            c.addView(text("No network connection", 17, true));
            c.addView(sub("Connect to Wi-Fi or enable mobile data."));
        }
        for (android.net.Network n : networks) {
            android.net.NetworkCapabilities caps = cm.getNetworkCapabilities(n);
            android.net.LinkProperties lp = cm.getLinkProperties(n);
            if (caps == null) continue;
            LinearLayout c = card();
            String type = DeviceInfo.transport(caps);
            c.addView(text(type + (n.equals(active) ? " · Active" : ""), 18, true));
            detail(c, "Internet", caps.hasCapability(android.net.NetworkCapabilities.NET_CAPABILITY_VALIDATED)
                ? "Connected and validated" : "Not validated");
            detail(c, "Metered", caps.hasCapability(android.net.NetworkCapabilities.NET_CAPABILITY_NOT_METERED) ? "No" : "Yes");
            detail(c, "Roaming", caps.hasCapability(android.net.NetworkCapabilities.NET_CAPABILITY_NOT_ROAMING) ? "No" : "Yes");
            if (caps.getLinkDownstreamBandwidthKbps() > 0)
                detail(c, "Estimated bandwidth", "↓ " + caps.getLinkDownstreamBandwidthKbps() / 1000.0
                    + " Mbps\n↑ " + caps.getLinkUpstreamBandwidthKbps() / 1000.0 + " Mbps");
            if (caps.hasTransport(android.net.NetworkCapabilities.TRANSPORT_WIFI)) {
                android.net.wifi.WifiManager wifi = getApplicationContext().getSystemService(android.net.wifi.WifiManager.class);
                if (wifi != null) {
                    android.net.wifi.WifiInfo info = wifi.getConnectionInfo();
                    if (info != null) {
                        String ssid = info.getSSID();
                        boolean known = ssid != null && !ssid.equals("<unknown ssid>") && !ssid.isEmpty();
                        detail(c, "Wi-Fi name", known ? ssid.replace("\"", "") : "Requires location permission");
                        if (info.getRssi() > -127) detail(c, "Signal", info.getRssi() + " dBm");
                        if (info.getLinkSpeed() > 0) detail(c, "Link speed", info.getLinkSpeed() + " Mbps");
                        if (info.getFrequency() > 0) detail(c, "Frequency", info.getFrequency() + " MHz");
                        if (!known) c.addView(button("Show Wi-Fi name", this::requestWifiName));
                    }
                }
            }
            if (lp != null) {
                detail(c, "Interface", lp.getInterfaceName());
                List<String> addresses = new ArrayList<>(), dns = new ArrayList<>(), gateways = new ArrayList<>();
                for (android.net.LinkAddress address : lp.getLinkAddresses()) addresses.add(address.toString());
                for (java.net.InetAddress address : lp.getDnsServers()) dns.add(address.getHostAddress());
                for (android.net.RouteInfo route : lp.getRoutes()) {
                    if (route.isDefaultRoute() && route.getGateway() != null && !route.getGateway().isAnyLocalAddress()) {
                        String gateway = route.getGateway().getHostAddress();
                        if (!gateways.contains(gateway)) gateways.add(gateway);
                    }
                }
                detail(c, "IP addresses", android.text.TextUtils.join("\n", addresses));
                detail(c, "Gateway", android.text.TextUtils.join("\n", gateways));
                detail(c, "DNS servers", android.text.TextUtils.join("\n", dns));
                detail(c, "Private DNS", lp.isPrivateDnsActive()
                    ? (lp.getPrivateDnsServerName() != null ? lp.getPrivateDnsServerName() : "Automatic")
                    : "Inactive");
                if (lp.getHttpProxy() != null)
                    detail(c, "Proxy", lp.getHttpProxy().getHost() + ":" + lp.getHttpProxy().getPort());
                if (Build.VERSION.SDK_INT >= 29 && lp.getMtu() > 0) detail(c, "MTU", String.valueOf(lp.getMtu()));
            }
        }

        LinearLayout totals = card();
        totals.addView(text("Traffic since device startup", 17, true));
        long rx = TrafficStats.getTotalRxBytes(), tx = TrafficStats.getTotalTxBytes();
        detail(totals, "Downloaded", rx < 0 ? "Unavailable" : Store.size(rx));
        detail(totals, "Uploaded", tx < 0 ? "Unavailable" : Store.size(tx));
        long mrx = TrafficStats.getMobileRxBytes(), mtx = TrafficStats.getMobileTxBytes();
        detail(totals, "Mobile", mrx < 0 || mtx < 0 ? "Unavailable" : Store.size((double) mrx + mtx));
        detail(totals, "Local firewall", MonitorVpnService.isRunning() ? "Active" : "Off");
        int saver = cm.getRestrictBackgroundStatus();
        detail(totals, "Data Saver", saver == ConnectivityManager.RESTRICT_BACKGROUND_STATUS_ENABLED ? "Enabled" :
            saver == ConnectivityManager.RESTRICT_BACKGROUND_STATUS_WHITELISTED ? "Enabled; NetMonitor exempt" : "Disabled");
        totals.addView(button("Android network settings", () -> openSettings(new Intent(Settings.ACTION_WIRELESS_SETTINGS))));

        LinearLayout device = card();
        device.addView(text("Device", 17, true));
        detail(device, "Manufacturer", Build.MANUFACTURER);
        detail(device, "Model", Build.MODEL);
        detail(device, "Android", Build.VERSION.RELEASE + " (API " + Build.VERSION.SDK_INT + ")");
        detail(device, "Security patch", Build.VERSION.SECURITY_PATCH);
        detail(device, "Architecture", android.text.TextUtils.join(", ", Build.SUPPORTED_ABIS));
    }

    private void requestWifiName() {
        if (checkSelfPermission(Manifest.permission.ACCESS_FINE_LOCATION) == PackageManager.PERMISSION_GRANTED) {
            toast("Turn on Android location services to display the Wi-Fi name.");
            openSettings(new Intent(Settings.ACTION_LOCATION_SOURCE_SETTINGS));
        } else {
            requestPermissions(new String[]{Manifest.permission.ACCESS_COARSE_LOCATION, Manifest.permission.ACCESS_FINE_LOCATION},
                LOCATION_REQUEST);
        }
    }

    private long previousCpuTime, previousCpuWall, previousSystemTotal, previousSystemIdle;

    private void hardware() {
        ActivityManager am = getSystemService(ActivityManager.class);
        ActivityManager.MemoryInfo mem = new ActivityManager.MemoryInfo();
        am.getMemoryInfo(mem);
        metric("Memory", Store.size(mem.totalMem - mem.availMem) + " / " + Store.size(mem.totalMem),
            (mem.totalMem - mem.availMem) / (double) mem.totalMem);

        StatFs fs = new StatFs(Environment.getDataDirectory().getAbsolutePath());
        long total = fs.getTotalBytes(), used = total - fs.getAvailableBytes();
        metric("Internal storage", Store.size(used) + " / " + Store.size(total)
            + "\n" + Store.size(fs.getAvailableBytes()) + " available", total == 0 ? -1 : used / (double) total);

        int cores = Runtime.getRuntime().availableProcessors();
        long frequency = 0;
        int count = 0;
        StringBuilder frequencies = new StringBuilder();
        for (int i = 0; i < cores; i++) {
            try (BufferedReader r = new BufferedReader(new FileReader("/sys/devices/system/cpu/cpu" + i + "/cpufreq/scaling_cur_freq"))) {
                long f = Long.parseLong(r.readLine().trim());
                frequency += f;
                count++;
                if (frequencies.length() > 0) frequencies.append("   ");
                frequencies.append("Core ").append(i + 1).append(": ").append(f / 1000).append(" MHz");
            } catch (Exception ignored) { }
        }
        String cpu = cores + " cores · " + Build.HARDWARE;
        if (Build.VERSION.SDK_INT >= 31 && !Build.SOC_MODEL.equals(Build.UNKNOWN)) cpu += "\n" + Build.SOC_MANUFACTURER + " " + Build.SOC_MODEL;
        if (count > 0) cpu += "\nAverage " + (frequency / count / 1000) + " MHz\n" + frequencies;

        double systemCpu = -1;
        try (BufferedReader r = new BufferedReader(new FileReader("/proc/stat"))) {
            String[] parts = r.readLine().trim().split("\\s+");
            long sum = 0;
            for (int i = 1; i < parts.length && i <= 8; i++) sum += Long.parseLong(parts[i]);
            long idle = Long.parseLong(parts[4]) + Long.parseLong(parts[5]);
            if (previousSystemTotal > 0 && sum > previousSystemTotal)
                systemCpu = 1 - (idle - previousSystemIdle) / (double) (sum - previousSystemTotal);
            previousSystemTotal = sum;
            previousSystemIdle = idle;
        } catch (Exception ignored) { }
        if (systemCpu >= 0) cpu = String.format(Locale.US, "%.1f%% system usage\n", systemCpu * 100) + cpu;
        metric("CPU", cpu, systemCpu);

        long cpuTime = android.os.Process.getElapsedCpuTime();
        long wall = android.os.SystemClock.elapsedRealtime();
        double ownCpu = previousCpuWall > 0 && wall > previousCpuWall
            ? (cpuTime - previousCpuTime) / (double) (wall - previousCpuWall) / cores : 0;
        previousCpuTime = cpuTime;
        previousCpuWall = wall;
        metric("NetMonitor CPU", String.format(Locale.US, "%.1f%% of total CPU capacity", ownCpu * 100), ownCpu);

        android.os.Debug.MemoryInfo own = new android.os.Debug.MemoryInfo();
        android.os.Debug.getMemoryInfo(own);
        metric("NetMonitor memory", Store.size(own.getTotalPss() * 1024.0), -1);

        try (BufferedReader r = new BufferedReader(new FileReader("/proc/self/io"))) {
            String line;
            long read = -1, written = -1;
            while ((line = r.readLine()) != null) {
                if (line.startsWith("read_bytes:")) read = Long.parseLong(line.substring(11).trim());
                if (line.startsWith("write_bytes:")) written = Long.parseLong(line.substring(12).trim());
            }
            if (read >= 0 && written >= 0)
                metric("NetMonitor storage I/O", "Read " + Store.size(read) + " · Written " + Store.size(written), -1);
        } catch (Exception ignored) { }

        android.app.ActivityManager activityManager = am;
        String gl = activityManager.getDeviceConfigurationInfo().getGlEsVersion();
        metric("Graphics", "OpenGL ES " + gl + "\n" + getResources().getDisplayMetrics().widthPixels + " × "
            + getResources().getDisplayMetrics().heightPixels + " display", -1);

        BatteryManager battery = getSystemService(BatteryManager.class);
        int level = battery.getIntProperty(BatteryManager.BATTERY_PROPERTY_CAPACITY);
        Intent batteryIntent = registerReceiver(null, new android.content.IntentFilter(Intent.ACTION_BATTERY_CHANGED));
        String batteryText = level + "%" + (battery.isCharging() ? " · charging" : "");
        if (batteryIntent != null) {
            int temp = batteryIntent.getIntExtra(BatteryManager.EXTRA_TEMPERATURE, Integer.MIN_VALUE);
            if (temp != Integer.MIN_VALUE) batteryText += String.format(Locale.US, " · %.1f °C", temp / 10.0);
            int voltage = batteryIntent.getIntExtra(BatteryManager.EXTRA_VOLTAGE, -1);
            if (voltage > 0) batteryText += String.format(Locale.US, " · %.2f V", voltage / 1000.0);
        }
        metric("Battery", batteryText, level >= 0 && level <= 100 ? level / 100.0 : -1);

        PowerManager power = getSystemService(PowerManager.class);
        String[] thermal = {"Normal", "Light", "Moderate", "Severe", "Critical", "Emergency", "Shutdown"};
        int status = power.getCurrentThermalStatus();
        metric("Thermal status", thermal[Math.max(0, Math.min(thermal.length - 1, status))]
            + (power.isPowerSaveMode() ? " · Battery saver on" : ""), -1);

        long uptime = android.os.SystemClock.elapsedRealtime() / 1000;
        metric("Device", Build.MANUFACTURER + " " + Build.MODEL + " · Android " + Build.VERSION.RELEASE, -1);
        metric("Uptime", (uptime / 86400) + "d " + (uptime / 3600 % 24) + "h " + (uptime / 60 % 24) + "m", -1);
    }

    private void metric(String name, String value, double fraction) {
        LinearLayout c = card();
        c.addView(text(name, 16, true));
        c.addView(sub(value));
        if (fraction >= 0) {
            ProgressBar p = new ProgressBar(this, null, android.R.attr.progressBarStyleHorizontal);
            p.setMax(1000);
            p.setProgress((int) (Math.max(0, Math.min(1, fraction)) * 1000));
            c.addView(p, new LinearLayout.LayoutParams(-1, dp(10)));
        }
    }

    private void settings() {
        LinearLayout appearance = card();
        appearance.addView(text("Appearance", 17, true));
        String[] themes = {"Dark", "Daylight", "Light glass", "System"};
        Spinner theme = spinner(themes, indexOf(themes, themeName()));
        theme.setContentDescription("Theme");
        onSelect(theme, i -> {
            if (!themes[i].equals(themeName())) {
                store.prefs.edit().putString("theme", themes[i]).apply();
                recreate();
            }
        });
        appearance.addView(theme, new LinearLayout.LayoutParams(-1, dp(48)));
        appearance.addView(preference("Show speeds in bits per second", "bits", false));

        LinearLayout monitoring = card();
        monitoring.addView(text("Monitoring and notifications", 17, true));
        monitoring.addView(toggle("Continuous background monitoring", MonitorService.running, checked -> {
            store.prefs.edit().putBoolean("backgroundMonitor", checked).apply();
            if (checked) {
                requestNotifications();
                startForegroundService(new Intent(this, MonitorService.class));
            } else stopService(new Intent(this, MonitorService.class));
        }));
        monitoring.addView(sub("Without continuous monitoring, Android checks usage approximately every 15 minutes."));
        monitoring.addView(preference("Show notifications", "notifications", true));
        monitoring.addView(preference("Alert when a new application uses the network", "notifyNew", true));
        monitoring.addView(preference("Alert when an application transfers 200 MB in an hour", "notifyUnusual", true));
        monitoring.addView(preference("Alert about blocked connections", "notifyBlocked", true));
        monitoring.addView(preference("Alert when the network or DNS servers change", "notifyNetwork", true));
        monitoring.addView(preference("Restore firewall and monitoring after restart", "restoreBoot", true));
        monitoring.addView(button("Notification permissions", () -> {
            if (Build.VERSION.SDK_INT >= 33 && checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED)
                requestNotifications();
            else startActivity(new Intent(Settings.ACTION_APP_NOTIFICATION_SETTINGS).putExtra(Settings.EXTRA_APP_PACKAGE, getPackageName()));
        }));
        monitoring.addView(sub(store.hasUsageAccess() ? "Usage access: granted" : "Usage access: not granted"));
        monitoring.addView(button("Usage access settings", this::openUsageAccess));
        monitoring.addView(button("Android battery settings", () -> openSettings(new Intent(Settings.ACTION_IGNORE_BATTERY_OPTIMIZATION_SETTINGS))));

        LinearLayout privacy = card();
        privacy.addView(text("History and privacy", 17, true));
        privacy.addView(sub("Keep history for (days)"));
        EditText retention = number(String.valueOf(store.prefs.getInt("retention", 30)));
        privacy.addView(retention);
        privacy.addView(button("Save retention", () -> {
            try {
                int days = Integer.parseInt(retention.getText().toString().trim());
                if (days < 1 || days > 365) throw new NumberFormatException();
                store.prefs.edit().putInt("retention", days).putLong("lastSync", 0).apply();
                worker.execute(() -> store.sync(true));
                toast("Retention saved.");
            } catch (NumberFormatException e) {
                toast("Enter a retention period from 1 to 365 days.");
            }
        }));
        privacy.addView(button("Clear traffic history", () -> confirm(
            "Delete NetMonitor's recorded history? Android retains its own system statistics; NetMonitor will only show traffic recorded after clearing.", () -> {
                worker.execute(() -> {
                    MonitorVpnService.forgetRecords();
                    store.clearHistory();
                    main.post(this::load);
                });
            })));
        privacy.addView(sub("NetMonitor stores connection metadata only. It does not store the contents of network traffic."));

        LinearLayout updates = card();
        updates.addView(text("Updates", 17, true));
        updates.addView(sub("Installed version " + Background.version(this)));
        updates.addView(sub("Check for updates automatically"));
        String[] values = {"daily", "weekly", "monthly", "never"};
        Spinner frequency = spinner(new String[]{"Daily", "Weekly", "Monthly", "Never"},
            indexOf(values, store.prefs.getString("updates", "daily")));
        frequency.setContentDescription("Update frequency");
        onSelect(frequency, i -> store.prefs.edit().putString("updates", values[i]).apply());
        updates.addView(frequency, new LinearLayout.LayoutParams(-1, dp(48)));
        TextView status = sub(checkingUpdates ? "Checking for updates…" :
            update == null ? "Updates have not been checked yet." : update.message);
        updates.addView(status);
        Button check = button("Check for updates", () -> {
            if (checkingUpdates) return;
            checkingUpdates = true;
            status.setText("Checking for updates…");
            networkWorker.execute(() -> {
                Background.Update result = Background.checkUpdates(getApplicationContext());
                main.post(() -> {
                    checkingUpdates = false;
                    if (isDestroyed()) return;
                    update = result;
                    if (page.equals("Settings")) render();
                    if (result.available) showUpdateDialog(result);
                });
            });
        });
        check.setEnabled(!checkingUpdates);
        updates.addView(check);
        if (update != null && update.available) {
            final Background.Update available = update;
            if (available.version.equals(store.prefs.getString("skippedUpdate", "")))
                updates.addView(sub("You skipped this version."));
            if (!available.notes.isEmpty()) {
                TextView notes = sub(available.notes);
                notes.setMaxLines(8);
                notes.setEllipsize(android.text.TextUtils.TruncateAt.END);
                updates.addView(notes);
            }
            if (Updates.downloading) {
                updates.addView(button("Cancel download", () -> Updates.cancelled = true));
            } else if (Updates.ready(this, available)) {
                updates.addView(primary("Install update", () -> {
                    Updates.install(this, available);
                    if (updateStatusView != null) updateStatusView.setText(Updates.status);
                }));
            } else if (!available.apkUrl.isEmpty()) {
                updates.addView(primary("Download update", () -> startUpdateDownload(available)));
            }
            updateStatusView = sub(Updates.status);
            updates.addView(updateStatusView);
            if (!Updates.downloading && !available.version.equals(store.prefs.getString("skippedUpdate", "")))
                updates.addView(button("Skip this version", () -> skipUpdate(available)));
            updates.addView(button("View release on GitHub", () ->
                openSettings(new Intent(Intent.ACTION_VIEW, Uri.parse(available.url)))));
        }

        LinearLayout about = card();
        about.addView(text("About NetMonitor", 17, true));
        about.addView(sub("NetMonitor for Android " + Background.version(this) + " · MIT License"));
        about.addView(button("Open-source project on GitHub", () ->
            openSettings(new Intent(Intent.ACTION_VIEW, Uri.parse("https://github.com/NitroXander/Net-Monitor")))));
    }

    private boolean checkingUpdates;

    private void startUpdateDownload(Background.Update u) {
        Updates.download(this, u);
        if (!page.equals("Settings")) navigate("Settings");
        else render();
    }

    private void skipUpdate(Background.Update u) {
        store.prefs.edit().putString("skippedUpdate", u.version).apply();
        toast("Version " + u.version + " will be skipped.");
        if (page.equals("Settings")) render();
    }

    private void showPendingUpdate() {
        if (!resumed || updateDialogShowing || isFinishing()) return;
        if (store.prefs.getString("updates", "daily").equals("never")) return;
        Background.Update saved = Background.savedUpdate(this);
        if (!saved.available) return;
        if (saved.version.equals(store.prefs.getString("skippedUpdate", ""))) return;
        if (saved.version.equals(store.prefs.getString("promptedUpdate", ""))) return;
        update = saved;
        store.prefs.edit().putString("promptedUpdate", saved.version).apply();
        showUpdateDialog(saved);
    }

    private void showUpdateDialog(Background.Update u) {
        if (isFinishing() || isDestroyed() || updateDialogShowing) return;
        updateDialogShowing = true;
        String message = u.message;
        if (!u.notes.isEmpty()) message += "\n\n" + u.notes;
        AlertDialog.Builder b = new AlertDialog.Builder(this)
            .setTitle("Update available")
            .setMessage(message)
            .setNegativeButton("Later", null)
            .setNeutralButton("Skip this version", (d, w) -> skipUpdate(u));
        if (Updates.ready(this, u)) b.setPositiveButton("Install", (d, w) -> Updates.install(this, u));
        else if (!u.apkUrl.isEmpty()) b.setPositiveButton("Download", (d, w) -> startUpdateDownload(u));
        else b.setPositiveButton("View release", (d, w) -> openSettings(new Intent(Intent.ACTION_VIEW, Uri.parse(u.url))));
        AlertDialog dialog = b.create();
        dialog.setOnDismissListener(d -> updateDialogShowing = false);
        dialog.show();
    }

    private void openUsageAccess() {
        Intent specific = new Intent(Settings.ACTION_USAGE_ACCESS_SETTINGS, Uri.parse("package:" + getPackageName()));
        try {
            startActivity(specific);
        } catch (RuntimeException e) {
            openSettings(new Intent(Settings.ACTION_USAGE_ACCESS_SETTINGS));
        }
    }

    private void openSettings(Intent intent) {
        try {
            startActivity(intent);
        } catch (RuntimeException e) {
            toast("This action is not available on this device.");
        }
    }

    private Switch preference(String label, String key, boolean def) {
        return toggle(label, store.prefs.getBoolean(key, def), checked -> {
            store.prefs.edit().putBoolean(key, checked).apply();
            if (checked && key.equals("notifications")) requestNotifications();
        });
    }

    private void requestNotifications() {
        if (Build.VERSION.SDK_INT >= 33 && checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED)
            requestPermissions(new String[]{Manifest.permission.POST_NOTIFICATIONS}, NOTIFICATION_REQUEST);
    }

    @Override protected void onActivityResult(int requestCode, int resultCode, Intent data) {
        super.onActivityResult(requestCode, resultCode, data);
        if (requestCode == VPN_REQUEST) {
            if (resultCode == RESULT_OK) launchVpn();
            else toast("VPN permission was not granted.");
        } else if (requestCode == EXPORT_REQUEST && resultCode == RESULT_OK && data != null && data.getData() != null) {
            try (OutputStream out = getContentResolver().openOutputStream(data.getData())) {
                if (out == null) throw new java.io.IOException("Could not open file.");
                if (exportData.isEmpty()) {
                    try (java.io.FileInputStream in = new java.io.FileInputStream(new java.io.File(getCacheDir(), "export.csv"))) {
                        byte[] buffer = new byte[8192];
                        int n;
                        while ((n = in.read(buffer)) != -1) out.write(buffer, 0, n);
                    }
                } else out.write(exportData.getBytes(StandardCharsets.UTF_8));
                toast("Connections exported.");
            } catch (Exception e) {
                toast("Could not export connections: " + e.getMessage());
            }
        }
    }

    private LinearLayout card() { return card(content); }

    private LinearLayout card(LinearLayout parent) {
        LinearLayout c = new LinearLayout(this);
        c.setOrientation(LinearLayout.VERTICAL);
        c.setPadding(dp(16), dp(14), dp(16), dp(14));
        GradientDrawable background = shape(panel(), 14);
        if (glass()) {
            background.setColors(new int[]{0xccffffff, 0x99ffffff});
            background.setOrientation(GradientDrawable.Orientation.TL_BR);
        }
        background.setStroke(dp(1), border());
        c.setBackground(background);
        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(-1, -2);
        lp.topMargin = dp(12);
        parent.addView(c, lp);
        return c;
    }

    private LinearLayout horizontal() {
        LinearLayout l = new LinearLayout(this);
        l.setOrientation(LinearLayout.HORIZONTAL);
        return l;
    }

    private LinearLayout dialogBox() {
        LinearLayout l = new LinearLayout(this);
        l.setOrientation(LinearLayout.VERTICAL);
        l.setPadding(dp(20), dp(8), dp(20), dp(8));
        return l;
    }

    private TextView text(String value, int size, boolean bold) {
        TextView t = new TextView(this);
        t.setText(value);
        t.setTextSize(size);
        t.setTextColor(fg());
        t.setPadding(0, dp(2), 0, dp(2));
        if (bold) t.setTypeface(Typeface.DEFAULT, Typeface.BOLD);
        return t;
    }

    private TextView sub(String value) {
        TextView t = text(value, 13, false);
        t.setTextColor(muted());
        return t;
    }

    private android.graphics.drawable.Drawable ripple(int color, int radius) {
        return new android.graphics.drawable.RippleDrawable(
            android.content.res.ColorStateList.valueOf(dark ? 0x33ffffff : 0x22000000),
            shape(color, radius), null);
    }

    private Button button(String label, Runnable action) {
        Button b = new Button(this);
        b.setText(label);
        b.setAllCaps(false);
        b.setTextSize(14);
        b.setTextColor(new android.content.res.ColorStateList(
            new int[][]{new int[]{-android.R.attr.state_enabled}, new int[]{}},
            new int[]{muted(), fg()}));
        b.setBackground(ripple(secondary(), 10));
        b.setMinHeight(dp(48));
        b.setMinimumHeight(dp(48));
        b.setMinWidth(0);
        b.setMinimumWidth(0);
        b.setPadding(dp(12), dp(8), dp(12), dp(8));
        b.setStateListAnimator(null);
        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(-1, -2);
        lp.topMargin = dp(6);
        lp.bottomMargin = dp(2);
        b.setLayoutParams(lp);
        b.setOnClickListener(v -> action.run());
        return b;
    }

    private Button primary(String label, Runnable action) {
        Button b = button(label, action);
        b.setBackground(ripple(0xff2878d0, 10));
        b.setTextColor(Color.WHITE);
        b.setTypeface(Typeface.DEFAULT, Typeface.BOLD);
        return b;
    }

    private interface Changed { void changed(boolean value); }
    private interface Selected { void selected(int index); }

    private void styleSwitch(Switch s) {
        int[][] states = {new int[]{android.R.attr.state_checked}, new int[]{}};
        s.setThumbTintList(new android.content.res.ColorStateList(states,
            new int[]{accent(), dark ? 0xffa0a8c0 : 0xfff5f5f5}));
        s.setTrackTintList(new android.content.res.ColorStateList(states,
            new int[]{dark ? 0xff2b527d : 0xff9fc5f5, dark ? 0xff454c64 : 0xffaab2c2}));
    }

    private Switch toggle(String label, boolean value, Changed changed) {
        Switch s = new Switch(this);
        s.setText(label);
        s.setTextColor(fg());
        s.setTextSize(14);
        s.setMinHeight(dp(52));
        s.setPadding(0, dp(10), 0, dp(10));
        s.setSwitchPadding(dp(12));
        s.setChecked(value);
        styleSwitch(s);
        s.setOnCheckedChangeListener((button, checked) -> changed.changed(checked));
        return s;
    }

    private CheckBox check(String label, boolean value) {
        CheckBox c = new CheckBox(this);
        c.setText(label);
        c.setTextColor(fg());
        c.setMinHeight(dp(48));
        c.setChecked(value);
        return c;
    }

    private EditText number(String value) {
        EditText e = new EditText(this);
        e.setInputType(InputType.TYPE_CLASS_NUMBER | InputType.TYPE_NUMBER_FLAG_DECIMAL);
        e.setText(value);
        e.setSingleLine(true);
        e.setTextColor(fg());
        e.setMinHeight(dp(48));
        return e;
    }

    private Spinner spinner(String[] values, int selected) {
        Spinner s = new Spinner(this);
        ArrayAdapter<String> adapter = new ArrayAdapter<String>(this, android.R.layout.simple_spinner_item, values) {
            @Override public View getView(int position, View convertView, ViewGroup parent) {
                TextView t = (TextView) super.getView(position, convertView, parent);
                t.setTextColor(fg());
                t.setTextSize(14);
                t.setGravity(Gravity.CENTER_VERTICAL);
                t.setSingleLine(true);
                t.setEllipsize(android.text.TextUtils.TruncateAt.END);
                t.setPadding(dp(12), 0, dp(28), 0);
                return t;
            }
            @Override public View getDropDownView(int position, View convertView, ViewGroup parent) {
                TextView t = text(getItem(position), 15, false);
                t.setMinHeight(dp(48));
                t.setGravity(Gravity.CENTER_VERTICAL);
                t.setPadding(dp(14), dp(12), dp(14), dp(12));
                t.setBackgroundColor(panel());
                return t;
            }
        };
        adapter.setDropDownViewResource(android.R.layout.simple_spinner_dropdown_item);
        s.setAdapter(adapter);
        s.setSelection(Math.max(0, selected));
        s.setMinimumHeight(dp(48));
        android.graphics.drawable.Drawable arrow = new android.graphics.drawable.Drawable() {
            private final android.graphics.Paint paint = new android.graphics.Paint(android.graphics.Paint.ANTI_ALIAS_FLAG);
            @Override public void draw(android.graphics.Canvas canvas) {
                android.graphics.Rect bounds = getBounds();
                float x = bounds.right - dp(18), y = bounds.exactCenterY();
                paint.setColor(muted());
                paint.setStrokeWidth(dp(2));
                paint.setStyle(android.graphics.Paint.Style.STROKE);
                paint.setStrokeCap(android.graphics.Paint.Cap.ROUND);
                android.graphics.Path path = new android.graphics.Path();
                path.moveTo(x - dp(4), y - dp(2));
                path.lineTo(x, y + dp(2));
                path.lineTo(x + dp(4), y - dp(2));
                canvas.drawPath(path, paint);
            }
            @Override public void setAlpha(int alpha) { paint.setAlpha(alpha); }
            @Override public void setColorFilter(android.graphics.ColorFilter filter) { paint.setColorFilter(filter); }
            @Override public int getOpacity() { return android.graphics.PixelFormat.TRANSLUCENT; }
        };
        GradientDrawable background = shape(panel(), 10);
        background.setStroke(dp(1), border());
        s.setBackground(new android.graphics.drawable.LayerDrawable(
            new android.graphics.drawable.Drawable[]{background, arrow}));
        s.setPopupBackgroundDrawable(shape(panel(), 10));
        return s;
    }

    private void onSelect(Spinner s, Selected selected) {
        s.setOnItemSelectedListener(new AdapterView.OnItemSelectedListener() {
            private int previous = s.getSelectedItemPosition();
            @Override public void onItemSelected(AdapterView<?> parent, View view, int position, long id) {
                if (position == previous) return;
                previous = position;
                selected.selected(position);
            }
            @Override public void onNothingSelected(AdapterView<?> parent) {}
        });
    }

    private View usageRow(Store.Usage u, long total) {
        LinearLayout row = new LinearLayout(this);
        row.setOrientation(LinearLayout.VERTICAL);
        row.setPadding(0, dp(8), 0, dp(4));
        row.addView(appHeader(u.uid, u.name, "↓ " + Store.size(u.rx) + "    ↑ " + Store.size(u.tx)));
        row.addView(progress(u.rx + u.tx, total));
        row.setOnClickListener(v -> {
            appFilter = u.uid;
            navigate("Applications");
        });
        return row;
    }

    private void confirm(String message, Runnable action) {
        new AlertDialog.Builder(this).setMessage(message)
            .setPositiveButton("Confirm", (d, w) -> action.run())
            .setNegativeButton("Cancel", null).show();
    }

    private void toast(String message) {
        Toast.makeText(this, message, Toast.LENGTH_LONG).show();
    }

    private static String planAmount(long bytes, boolean gb) {
        return decimal(bytes / (1024.0 * 1024 * (gb ? 1024 : 1)));
    }

    private static String decimal(double value) {
        return String.format(Locale.US, "%.4f", value).replaceAll("\\.?0+$", "");
    }

    private static int indexOf(String[] values, String value) {
        for (int i = 0; i < values.length; i++) if (values[i].equals(value)) return i;
        return 0;
    }
}
