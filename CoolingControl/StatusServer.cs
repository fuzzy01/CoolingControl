namespace CoolingControl;

using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Prometheus;
using Serilog;

public partial class StatusServer : IHostedService, IDisposable
{
    private static readonly CollectorRegistry Registry = Metrics.NewCustomRegistry();
    private static readonly Gauge SensorGauge = Metrics.WithCustomRegistry(Registry).CreateGauge(
        "sensor_value", "Current sensor value", labelNames: ["name"]);
    private static readonly Gauge ControlGauge = Metrics.WithCustomRegistry(Registry).CreateGauge(
        "control_output", "Current control output (%)", labelNames: ["name"]);

    private readonly ConfigHelper _config;
    private readonly HardwareCatalog _hardwareCatalog;
    private readonly IStatusSnapshot _statusSnapshot;
    private readonly CalibrationRequest _calibration;
    private readonly ConfigReload _reload;
    private readonly ScriptEditor _scriptEditor;
    private HttpListener? _httpListener;
    private Task? _listenerTask;
    private CancellationTokenSource? _cts;
    private bool _disposed;

    public StatusServer(
        ConfigHelper config,
        HardwareCatalog hardwareCatalog,
        IStatusSnapshot statusSnapshot,
        CalibrationRequest calibration,
        ConfigReload reload,
        LoadedScriptState loadedScript)
    {
        _config = config;
        _hardwareCatalog = hardwareCatalog;
        _statusSnapshot = statusSnapshot;
        _calibration = calibration;
        _reload = reload;
        _scriptEditor = new ScriptEditor(config, loadedScript, reload, calibration);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_config.Config.StatusServerEnabled)
        {
            Log.Information("Status server is disabled");
            return Task.CompletedTask;
        }

        _cts = new CancellationTokenSource();
        _httpListener = new HttpListener();
        var prefix = $"http://{_config.Config.StatusServerBindAddress}:{_config.Config.StatusServerPort}/";
        _httpListener.Prefixes.Add(prefix);

        try
        {
            _httpListener.Start();
            Log.Information("Status server started on {Prefix}", prefix);
        }
        catch (HttpListenerException ex)
        {
            Log.Error(ex, "Failed to start status server on {Prefix}", prefix);
            return Task.CompletedTask;
        }

        _listenerTask = Task.Run(() => ListenLoop(_cts.Token), _cts.Token);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (_httpListener == null) return Task.CompletedTask;

        _cts?.Cancel();
        _httpListener.Stop();
        _httpListener.Close();

        try
        {
            _listenerTask?.Wait(TimeSpan.FromSeconds(5), cancellationToken);
        }
        catch { }

        Log.Information("Status server stopped");
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _cts?.Dispose();
        _httpListener?.Close();
        _disposed = true;
    }

    private void ListenLoop(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && _httpListener?.IsListening == true)
        {
            try
            {
                var context = _httpListener.GetContext();
        _ = Task.Run(() => HandleRequest(context, cancellationToken), cancellationToken);
            }
            catch (HttpListenerException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error in status server listener loop");
            }
        }
    }

    private async Task HandleRequest(HttpListenerContext context, CancellationToken cancellationToken)
    {
        try
        {
            var path = context.Request.Url?.LocalPath ?? "/";
            var response = context.Response;

            if (path == "/api/status")
            {
                HandleApiStatus(response);
            }
            else if (path == "/api/profile")
            {
                HandleSetProfile(context);
            }
            else if (path == "/api/config" && string.Equals(context.Request.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
            {
                HandleApiConfig(response);
            }
            else if (path == "/api/hardware" && string.Equals(context.Request.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
            {
                HandleApiHardware(response);
            }
            else if (path == "/api/calibrate")
            {
                HandleCalibration(context);
            }
            else if (path == "/api/reload")
            {
                HandleReload(context);
            }
            else if (path == "/api/script/reload")
            {
                HandleScriptReload(context);
            }
            else if (path == "/api/script/validate")
            {
                HandleScriptValidate(context);
            }
            else if (path == "/api/script/curves/rewrite")
            {
                HandleScriptCurveRewrite(context);
            }
            else if (path == "/api/script/curves")
            {
                HandleScriptCurves(context);
            }
            else if (path == "/api/script/revert")
            {
                HandleScriptRevert(context);
            }
            else if (path == "/api/script")
            {
                HandleApiScript(context);
            }
            else if (path == "/script")
            {
                HandleScriptPage(context);
            }
            else if (path == "/config")
            {
                HandleHardwarePage(response);
            }
            else if (TryOrderRoute(path, out var orderCollection))
            {
                HandleReorder(context, orderCollection);
            }
            else if (TryHardwareRoute(path, out var collection, out var alias))
            {
                HandleHardwareEntry(context, collection, alias);
            }
            else if (path == "/metrics")
            {
                await HandleMetricsAsync(response);
            }
            else if (path == "/" || path == "")
            {
                HandleHtmlDashboard(response);
            }
            else
            {
                response.StatusCode = 404;
                response.Close();
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error handling status server request");
            try
            {
                context.Response.StatusCode = 500;
                context.Response.Close();
            }
            catch { }
        }
    }

    private void HandleApiStatus(HttpListenerResponse response)
    {
        var (sensors, controls, controlRpm, lastUpdate) = _statusSnapshot.GetSnapshot();
        var (sensorHistory, controlHistory) = _statusSnapshot.GetHistory();
        var (configuredSensors, _) = _config.SnapshotEntries();
        var uptime = DateTime.UtcNow - _statusSnapshot.StartTime;

        var data = new
        {
            uptime = FormatTimeSpan(uptime),
            lastUpdate = lastUpdate.ToString("O"),
            port = _config.Config.StatusServerPort,
            updateInterval = _config.Config.UpdateIntervalMs,
            scriptPath = _config.Config.ScriptPath,
            logLevel = _config.Config.LogLevel,
            activeProfile = _config.GetActiveProfile(),
            profiles = _config.Config.Profiles ?? [],
            alerts = _statusSnapshot.GetAlerts().Select(alert => new { key = alert.Key, message = alert.Message }),
            alertMax = AlertEvaluator.AlertLimits(configuredSensors),
            sensors,
            controls,
            controlRpm,
            history = new { sensors = sensorHistory, controls = controlHistory }
        };

        var json = JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true });
        var buffer = Encoding.UTF8.GetBytes(json);

        response.ContentType = "application/json";
        response.ContentLength64 = buffer.Length;
        response.OutputStream.Write(buffer, 0, buffer.Length);
        response.OutputStream.Flush();
        response.Close();
    }

    private void HandleSetProfile(HttpListenerContext context)
    {
        var request = context.Request;
        var response = context.Response;

        if (!request.IsLocal)
        {
            response.StatusCode = 403;
            response.Close();
            return;
        }

        if (!string.Equals(request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
        {
            response.StatusCode = 405;
            response.Close();
            return;
        }

        string? name;
        try
        {
            using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
            using var doc = JsonDocument.Parse(reader.ReadToEnd());
            name = null;
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in doc.RootElement.EnumerateObject())
                {
                    if (!property.Name.Equals("name", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (property.Value.ValueKind == JsonValueKind.String)
                        name = property.Value.GetString();
                    break;
                }
            }
        }
        catch (JsonException)
        {
            response.StatusCode = 400;
            response.Close();
            return;
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            response.StatusCode = 400;
            response.Close();
            return;
        }

        try
        {
            _config.SetActiveProfile(name);
        }
        catch (ArgumentException)
        {
            response.StatusCode = 400;
            response.Close();
            return;
        }

        var json = JsonSerializer.Serialize(new { name = _config.GetActiveProfile() });
        var buffer = Encoding.UTF8.GetBytes(json);
        response.StatusCode = 200;
        response.ContentType = "application/json";
        response.ContentLength64 = buffer.Length;
        response.OutputStream.Write(buffer, 0, buffer.Length);
        response.OutputStream.Flush();
        response.Close();
    }

    private async Task HandleMetricsAsync(HttpListenerResponse response)
    {
        var (sensors, controls, _, _) = _statusSnapshot.GetSnapshot();

        foreach (var (name, value) in sensors)
            if (value.HasValue)
                SensorGauge.WithLabels(name).Set(value.Value);

        foreach (var (name, value) in controls)
            ControlGauge.WithLabels(name).Set(value);

        response.ContentType = "text/plain; version=0.0.4; charset=utf-8";
        await Registry.CollectAndExportAsTextAsync(response.OutputStream);
        response.Close();
    }

    private void HandleHtmlDashboard(HttpListenerResponse response)    {
        var html = GenerateHtml();
        var buffer = Encoding.UTF8.GetBytes(html);

        response.ContentType = "text/html; charset=utf-8";
        response.ContentLength64 = buffer.Length;
        response.OutputStream.Write(buffer, 0, buffer.Length);
        response.OutputStream.Flush();
        response.Close();
    }

    internal const string DashboardPageHtml = """
<!DOCTYPE html>
<html>
<head>
    <meta charset='utf-8'>
    <meta name='viewport' content='width=device-width, initial-scale=1'>
    <title>CoolingControl Status</title>
    <script>
        (function () {
            var theme = 'light';
            try {
                var stored = localStorage.getItem('coolingcontrol-theme');
                if (stored === 'dark' || stored === 'light') theme = stored;
            } catch (e) {}
            document.documentElement.setAttribute('data-theme', theme);
            document.documentElement.style.colorScheme = theme;
        })();
    </script>
    <script src='https://cdn.jsdelivr.net/npm/chart.js'></script>
    <style>
        * { margin: 0; padding: 0; box-sizing: border-box; }
        html { color-scheme: light; }
        body { font-family: -apple-system, BlinkMacSystemFont, 'Segoe UI', sans-serif; background: #f5f5f5; padding: 20px; }
        .container { max-width: 1400px; margin: 0 auto; background: white; border-radius: 8px; box-shadow: 0 2px 8px rgba(0,0,0,0.1); overflow: hidden; }
        .header { background: linear-gradient(135deg, #667eea 0%, #764ba2 100%); color: white; padding: 30px; }
        .header h1 { margin-bottom: 5px; font-size: 28px; }
        .header p { opacity: 0.9; font-size: 14px; }
        .content { padding: 30px; }
        .section { margin-bottom: 40px; }
        .section h2 { font-size: 20px; margin-bottom: 20px; color: #333; border-bottom: 2px solid #667eea; padding-bottom: 10px; }
        .metrics-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(150px, 1fr)); gap: 15px; margin-bottom: 20px; }
        .metric { padding: 12px; background: #f9f9f9; border-radius: 6px; border-left: 4px solid #667eea; }
        .metric-label { font-size: 12px; color: #666; text-transform: uppercase; letter-spacing: 0.5px; margin-bottom: 4px; }
        .metric-value { font-size: 18px; font-weight: 600; color: #333; font-variant-numeric: tabular-nums; }
        .metric-unit { font-size: 13px; color: #999; margin-left: 2px; }
        .metric-rpm { font-size: 13px; color: #888; display: block; margin-top: 2px; }
        .charts-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(400px, 1fr)); gap: 20px; }
        .chart-container { background: #fafafa; border-radius: 6px; padding: 15px; border: 1px solid #eee; position: relative; height: 250px; }
        .chart-title { font-size: 14px; font-weight: 600; color: #333; margin-bottom: 10px; }
        .info { padding: 15px; background: #f0f4ff; border-radius: 6px; border-left: 4px solid #667eea; margin-top: 20px; }
        .info-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(200px, 1fr)); gap: 15px; }
        .info-item { display: block; }
        .info-item-label { font-size: 12px; color: #666; display: block; }
        .info-item-value { font-size: 13px; color: #333; font-weight: 600; margin-top: 4px; display: block; overflow-wrap: anywhere; }
        .alerts { background: #fff4f4; color: #9b1c1c; border: 1px solid #f3c1c1; border-radius: 6px; padding: 12px 14px; margin-bottom: 20px; font-weight: 600; white-space: pre-line; }
        .profile-bar { display: flex; flex-wrap: nowrap; gap: 8px; align-items: center; padding: 16px 30px 0; }
        .profile-buttons { display: flex; flex-wrap: wrap; gap: 8px; flex: 1; min-width: 0; }
        .profile-bar a { flex: 0 0 auto; color: #667eea; font-family: inherit; font-size: 13px; font-weight: 600; text-decoration: none; white-space: nowrap; }
        .profile-links { margin-left: auto; display: flex; align-items: center; gap: 12px; flex: 0 0 auto; }
        .profile-btn { border: 1px solid #c5cdf5; background: white; color: #333; border-radius: 4px; padding: 4px 10px; font-family: inherit; font-size: 13px; font-weight: 600; cursor: pointer; }
        #theme-switch { border: 1px solid #c5cdf5; background: white; color: #333; border-radius: 4px; padding: 4px 10px; font-family: inherit; font-size: 13px; font-weight: 600; cursor: pointer; }
        .profile-btn.profile-active { background: #667eea; color: white; border-color: #667eea; }
        .muted { color: #999; }
        html[data-theme="dark"] { color-scheme: dark; }
        html[data-theme="dark"] body { background: #12151a; color: #e6e8eb; }
        html[data-theme="dark"] .container { background: #1c2128; box-shadow: 0 2px 8px rgba(0,0,0,0.45); }
        html[data-theme="dark"] .section h2 { color: #e6e8eb; }
        html[data-theme="dark"] .metric { background: #232a33; }
        html[data-theme="dark"] .metric-label { color: #9aa3ad; }
        html[data-theme="dark"] .metric-value { color: #e6e8eb; }
        html[data-theme="dark"] .metric-unit { color: #9aa3ad; }
        html[data-theme="dark"] .metric-rpm { color: #9aa3ad; }
        html[data-theme="dark"] .chart-container { background: #232a33; border-color: #3d4654; }
        html[data-theme="dark"] .chart-title { color: #e6e8eb; }
        html[data-theme="dark"] .info { background: #1a2233; }
        html[data-theme="dark"] .info-item-label { color: #9aa3ad; }
        html[data-theme="dark"] .info-item-value { color: #e6e8eb; }
        html[data-theme="dark"] .alerts { background: #3a1d1d; color: #fca5a5; border-color: #7f1d1d; }
        html[data-theme="dark"] .profile-bar a { color: #a5b4fc; }
        html[data-theme="dark"] .profile-btn { background: #1c2128; color: #e6e8eb; border-color: #3d4654; }
        html[data-theme="dark"] #theme-switch { background: #1c2128; color: #e6e8eb; border-color: #3d4654; }
        html[data-theme="dark"] .profile-btn.profile-active { background: #667eea; color: white; border-color: #667eea; }
        html[data-theme="dark"] .muted { color: #9aa3ad; }
        @media (max-width: 768px) { .charts-grid { grid-template-columns: 1fr; } .chart-container { height: 200px; } }
    </style>
</head>
<body>
    <div class='container'>
        <div class='header'>
            <h1>CoolingControl Status</h1>
            <p id='connection-status'>Connecting...</p>
        </div>
        <div class='profile-bar'>
            <div id='profile-buttons' class='profile-buttons'></div>
            <div class='profile-links'>
                <a href='/config'>Hardware config</a>
                <a href='/script'>Control script</a>
                <button type='button' id='theme-switch'>Dark</button>
            </div>
        </div>
        <div class='content' id='content'>
            <p class='muted'>Loading...</p>
        </div>
    </div>

    <script>
        const charts = {};
        const chartColors = ['#667eea', '#764ba2', '#f093fb', '#4facfe', '#43e97b', '#fa7231', '#ff6b6b', '#ffd93d'];
        let initialized = false;
        let colorIndex = 0;

        function sanitizeId(text) {
            return text.replace(/[^a-z0-9-]/gi, '-');
        }

        async function updateStatus() {
            try {
                const resp = await fetch('/api/status');
                if (!resp.ok) throw new Error('Failed to fetch status');
                const data = await resp.json();
                const hasSeries =
                    Object.keys(data.history.sensors).length > 0 ||
                    Object.keys(data.history.controls).length > 0 ||
                    Object.keys(data.sensors).length > 0 ||
                    Object.keys(data.controls).length > 0;
                if (!initialized && hasSeries) {
                    buildDashboard(data);
                    initialized = true;
                }
                updateProfileButtons(data);
                updateMetrics(data);
                updateCharts(data);
                document.getElementById('connection-status').textContent = 'Connected';
                document.getElementById('connection-status').style.color = '#4ade80';
            } catch (err) {
                document.getElementById('connection-status').textContent = 'Connection failed';
                document.getElementById('connection-status').style.color = '#f87171';
            }
        }

        function getUnit(alias) {
            const lowerAlias = alias.toLowerCase();
            if (lowerAlias.includes('fan') || lowerAlias.includes('rpm')) return 'RPM';
            if (lowerAlias.includes('power')) return 'W';
            if (lowerAlias.includes('load')) return '%';
            return '°C';
        }

        function buildDashboard(data) {
            const chartsHtml = '<div class="charts-grid">' +
                Object.entries(data.sensors).map(([alias, _]) =>
                    '<div class="chart-container"><div class="chart-title">' + escapeHtml(alias) + ' (' + getUnit(alias) + ')</div><canvas id="chart-sensor-' + sanitizeId(alias) + '"></canvas></div>'
                ).join('') +
                Object.entries(data.controls).map(([alias, _]) =>
                    '<div class="chart-container"><div class="chart-title">' + escapeHtml(alias) + ' (%)</div><canvas id="chart-control-' + sanitizeId(alias) + '"></canvas></div>'
                ).join('') +
                '</div>';

            const contentHtml = '<div id="alerts" class="alerts" style="display:none"></div>' +
                '<div class="section"><h2>Current Values</h2><div class="metrics-grid" id="metrics-grid"></div></div>' +
                '<div class="section"><h2>Trends (5 Minutes)</h2>' + chartsHtml + '</div>' +
                '<div class="info"><div class="info-grid"><div class="info-item"><div class="info-item-label">Uptime</div><div class="info-item-value" id="uptime"></div></div>' +
                '<div class="info-item"><div class="info-item-label">Last Update</div><div class="info-item-value" id="last-update"></div></div>' +
                '<div class="info-item"><div class="info-item-label">Update Interval</div><div class="info-item-value" id="update-interval"></div></div>' +
                '<div class="info-item"><div class="info-item-label">Script</div><div class="info-item-value" id="script-path"></div></div>' +
                '</div></div>';

            document.getElementById('content').innerHTML = contentHtml;
        }

        function updateMetrics(data) {
            const metricsGrid = document.getElementById('metrics-grid');
            if (!metricsGrid) return;

            const sensorsHtml = Object.entries(data.sensors).map(([alias, value]) => {
                const valueStr = value === null ? '—' : value.toFixed(1);
                const unit = getUnit(alias);
                return '<div class="metric"><div class="metric-label">' + escapeHtml(alias) + '</div><div class="metric-value">' + valueStr + '<span class="metric-unit">' + unit + '</span></div></div>';
            }).join('');

            const controlsHtml = Object.entries(data.controls).map(([alias, value]) => {
                const valueStr = value.toFixed(1);
                const rpm = data.controlRpm && data.controlRpm[alias] != null
                    ? '<span class="metric-rpm">' + Math.round(data.controlRpm[alias]) + ' RPM</span>'
                    : '';
                return '<div class="metric"><div class="metric-label">' + escapeHtml(alias) + '</div><div class="metric-value">' + valueStr + '<span class="metric-unit">%</span>' + rpm + '</div></div>';
            }).join('');

            metricsGrid.innerHTML = (sensorsHtml || '<p class="muted">No sensors</p>') + (controlsHtml || '<p class="muted">No controls</p>');

            const lastUpdateEl = document.getElementById('last-update');
            if (lastUpdateEl) lastUpdateEl.textContent = new Date(data.lastUpdate).toLocaleTimeString();
            const uptimeEl = document.getElementById('uptime');
            if (uptimeEl) uptimeEl.textContent = data.uptime;
            const intervalEl = document.getElementById('update-interval');
            if (intervalEl) intervalEl.textContent = data.updateInterval + ' ms';
            const scriptEl = document.getElementById('script-path');
            if (scriptEl) scriptEl.textContent = data.scriptPath;
            updateAlerts(data);
        }

        function updateAlerts(data) {
            const alertsEl = document.getElementById('alerts');
            if (!alertsEl) return;
            const alerts = (data.alerts || []).map(function (item) {
                return typeof item === 'string' ? item : item.message;
            }).filter(Boolean);
            if (alerts.length === 0) {
                alertsEl.style.display = 'none';
                alertsEl.textContent = '';
                return;
            }
            alertsEl.style.display = 'block';
            alertsEl.textContent = alerts.join('\n');
        }

        function updateProfileButtons(data) {
            const profileEl = document.getElementById('profile-buttons');
            if (!profileEl) return;
            const profiles = data.profiles || [];
            profileEl.innerHTML = profiles.map(function (name) {
                const active = name === data.activeProfile ? ' profile-active' : '';
                return '<button type="button" class="profile-btn' + active + '">' + escapeHtml(name) + '</button>';
            }).join('');
        }

        async function setProfile(name) {
            try {
                const resp = await fetch('/api/profile', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({ name: name })
                });
                if (!resp.ok) throw new Error('Failed to set profile');
            } catch (err) {
                const statusEl = document.getElementById('connection-status');
                statusEl.textContent = 'Profile change failed';
                statusEl.style.color = '#f87171';
            }
        }

        function chartThemeColors() {
            if (currentTheme() === 'dark')
                return { tick: '#9aa3ad', grid: '#3d4654', limit: '#f87171' };
            return { tick: '#666666', grid: 'rgba(0, 0, 0, 0.1)', limit: '#c53030' };
        }

        function themedScales(yOptions) {
            const colors = chartThemeColors();
            const y = yOptions || {};
            y.ticks = { color: colors.tick };
            y.grid = { color: colors.grid };
            y.border = { color: colors.grid };
            return {
                x: { display: false, grid: { color: colors.grid } },
                y: y
            };
        }

        function restyleCharts() {
            const colors = chartThemeColors();
            Object.keys(charts).forEach(function (chartId) {
                const chart = charts[chartId];
                if (!chart || !chart.options || !chart.options.scales) return;
                const y = chart.options.scales.y;
                if (y) {
                    if (y.ticks) y.ticks.color = colors.tick;
                    if (y.grid) y.grid.color = colors.grid;
                    if (y.border) y.border.color = colors.grid;
                }
                const x = chart.options.scales.x;
                if (x && x.grid) x.grid.color = colors.grid;
                if (chart.data.datasets.length > 1)
                    chart.data.datasets[1].borderColor = colors.limit;
                chart.update('none');
            });
        }

        function alertLimitDataset(history, limit) {
            return {
                label: 'Alert max',
                data: Array.from({length: history.length}, function () { return limit; }),
                borderColor: chartThemeColors().limit,
                borderDash: [4, 4],
                borderWidth: 1,
                tension: 0,
                pointRadius: 0,
                pointHoverRadius: 0,
                fill: false
            };
        }

        function applyAlertLimit(chart, history, limit) {
            const hasLimit = typeof limit === 'number' && !Number.isNaN(limit);
            if (hasLimit) {
                const dataset = alertLimitDataset(history, limit);
                if (chart.data.datasets.length > 1)
                    chart.data.datasets[1] = dataset;
                else
                    chart.data.datasets.push(dataset);
            } else if (chart.data.datasets.length > 1) {
                chart.data.datasets.pop();
            }
        }

        function updateCharts(data) {
            const alertMax = data.alertMax || {};
            Object.entries(data.history.sensors).forEach(([alias, history]) => {
                const canvasId = 'chart-sensor-' + sanitizeId(alias);
                const canvas = document.getElementById(canvasId);
                if (!canvas) return;

                const chartId = 'sensor-' + alias;
                const labels = Array.from({length: history.length}, (_, i) => i - history.length + 1);
                const limit = alertMax[alias];

                if (charts[chartId]) {
                    charts[chartId].data.labels = labels;
                    charts[chartId].data.datasets[0].data = history;
                    applyAlertLimit(charts[chartId], history, limit);
                    charts[chartId].update('none');
                } else {
                    const datasets = [{
                        label: alias,
                        data: history,
                        borderColor: chartColors[colorIndex % chartColors.length],
                        backgroundColor: chartColors[colorIndex % chartColors.length] + '15',
                        borderWidth: 2,
                        tension: 0.4,
                        pointRadius: 0,
                        pointHoverRadius: 4,
                        fill: true
                    }];
                    if (typeof limit === 'number' && !Number.isNaN(limit))
                        datasets.push(alertLimitDataset(history, limit));
                    charts[chartId] = new Chart(canvas.getContext('2d'), {
                        type: 'line',
                        data: {
                            labels: labels,
                            datasets: datasets
                        },
                        options: {
                            responsive: true,
                            maintainAspectRatio: false,
                            plugins: { legend: { display: false } },
                            scales: themedScales({ beginAtZero: false })
                        }
                    });
                    colorIndex++;
                }
            });

            Object.entries(data.history.controls).forEach(([alias, history]) => {
                const canvasId = 'chart-control-' + sanitizeId(alias);
                const canvas = document.getElementById(canvasId);
                if (!canvas) return;

                const chartId = 'control-' + alias;
                const labels = Array.from({length: history.length}, (_, i) => i - history.length + 1);

                if (charts[chartId]) {
                    charts[chartId].data.labels = labels;
                    charts[chartId].data.datasets[0].data = history;
                    charts[chartId].update('none');
                } else {
                    charts[chartId] = new Chart(canvas.getContext('2d'), {
                        type: 'line',
                        data: {
                            labels: labels,
                            datasets: [{
                                label: alias,
                                data: history,
                                borderColor: chartColors[colorIndex % chartColors.length],
                                backgroundColor: chartColors[colorIndex % chartColors.length] + '15',
                                borderWidth: 2,
                                tension: 0.4,
                                pointRadius: 0,
                                pointHoverRadius: 4,
                                fill: true
                            }]
                        },
                        options: {
                            responsive: true,
                            maintainAspectRatio: false,
                            plugins: { legend: { display: false } },
                            scales: themedScales({ min: 0, max: 100 })
                        }
                    });
                    colorIndex++;
                }
            });
        }

        function escapeHtml(text) {
            const div = document.createElement('div');
            div.textContent = text;
            return div.innerHTML;
        }

        function currentTheme() {
            return document.documentElement.getAttribute('data-theme') === 'dark' ? 'dark' : 'light';
        }

        function applyTheme(theme) {
            document.documentElement.setAttribute('data-theme', theme);
            document.documentElement.style.colorScheme = theme;
            const button = document.getElementById('theme-switch');
            if (button) button.textContent = theme === 'dark' ? 'Light' : 'Dark';
        }

        applyTheme(currentTheme());
        const themeSwitch = document.getElementById('theme-switch');
        if (themeSwitch) {
            themeSwitch.addEventListener('click', function () {
                const next = currentTheme() === 'dark' ? 'light' : 'dark';
                applyTheme(next);
                try { localStorage.setItem('coolingcontrol-theme', next); } catch (e) {}
                restyleCharts();
            });
        }

        document.addEventListener('click', function (event) {
            const button = event.target.closest('.profile-btn');
            if (!button) return;
            setProfile(button.textContent);
        });

        updateStatus();
        setInterval(updateStatus, 1000);
    </script>
</body>
</html>
""";

    private string GenerateHtml() => DashboardPageHtml;

    private static string FormatTimeSpan(TimeSpan ts)
    {
        if (ts.TotalDays >= 1)
            return $"{(int)ts.TotalDays}d {ts.Hours}h {ts.Minutes}m";
        if (ts.TotalHours >= 1)
            return $"{(int)ts.TotalHours}h {ts.Minutes}m {ts.Seconds}s";
        return $"{(int)ts.TotalMinutes}m {ts.Seconds}s";
    }
}
