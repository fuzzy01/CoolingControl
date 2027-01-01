using System.Net;
using System.Text;
using System.Text.Json;

namespace CoolingControl;

public partial class StatusServer
{
    private void HandleScriptPage(HttpListenerContext context)
    {
        var request = context.Request;
        var response = context.Response;
        if (!ScriptEditor.AllowLocal(request.IsLocal))
        {
            response.StatusCode = 403;
            response.Close();
            return;
        }

        if (!string.Equals(request.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
        {
            response.StatusCode = 405;
            response.Close();
            return;
        }

        var buffer = Encoding.UTF8.GetBytes(ScriptPageHtml);
        response.ContentType = "text/html; charset=utf-8";
        response.ContentLength64 = buffer.Length;
        response.OutputStream.Write(buffer, 0, buffer.Length);
        response.OutputStream.Flush();
        response.Close();
    }

    private void HandleApiScript(HttpListenerContext context)
    {
        if (!TryLocal(context, out var request, out var response))
            return;

        if (string.Equals(request.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                WriteScriptSnapshot(response, 200, _scriptEditor.Get(), null);
            }
            catch (InvalidOperationException ex)
            {
                WriteJson(response, 400, JsonSerializer.Serialize(new { message = ex.Message }));
            }
            return;
        }

        if (!string.Equals(request.HttpMethod, "PUT", StringComparison.OrdinalIgnoreCase))
        {
            response.StatusCode = 405;
            response.Close();
            return;
        }

        if (!TryReadScriptText(request, response, out var text))
            return;

        var saved = _scriptEditor.TrySave(text, out var statusCode, out var message);
        if (!saved)
        {
            WriteJson(response, statusCode, JsonSerializer.Serialize(new { message }));
            return;
        }

        WriteScriptSnapshot(response, 200, _scriptEditor.Get(), message);
    }

    private void HandleScriptValidate(HttpListenerContext context)
    {
        if (!TryLocal(context, out var request, out var response))
            return;

        if (!string.Equals(request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
        {
            response.StatusCode = 405;
            response.Close();
            return;
        }

        if (!TryReadScriptText(request, response, out var text))
            return;

        _scriptEditor.TryValidate(text, out var statusCode, out var result);
        WriteJson(response, statusCode, JsonSerializer.Serialize(new
        {
            ok = result.Ok,
            line = result.Line,
            message = result.Ok ? "The script loads." : result.Message
        }));
    }

    private void HandleScriptCurves(HttpListenerContext context)
    {
        if (!TryLocal(context, out var request, out var response))
            return;

        if (!string.Equals(request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
        {
            response.StatusCode = 405;
            response.Close();
            return;
        }

        if (!TryReadCurveBody(request, response, out var text, out _))
            return;

        var curves = CurveTables.Find(text).Select(curve => new
        {
            id = curve.Id,
            name = curve.Name,
            line = curve.Line,
            start = curve.Start,
            end = curve.End,
            editable = curve.Editable,
            reason = curve.Reason,
            points = curve.Points.Select(point => new
            {
                sensorValue = point.SensorValue,
                controlValue = point.ControlValue,
                comment = point.Comment
            })
        });
        WriteJson(response, 200, JsonSerializer.Serialize(new { curves }));
    }

    private void HandleScriptCurveRewrite(HttpListenerContext context)
    {
        if (!TryLocal(context, out var request, out var response))
            return;

        if (!string.Equals(request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
        {
            response.StatusCode = 405;
            response.Close();
            return;
        }

        if (!TryReadCurveBody(request, response, out var text, out var root))
            return;

        var name = OptionalString(root, "name") ?? "";
        if (!TryInt(root, "start", out var start) || !TryInt(root, "end", out var end))
        {
            WriteJson(response, 400, JsonSerializer.Serialize(new { message = "The curve identity does not match the posted text.", text }));
            return;
        }

        if (!TryReadPoints(root, out var points, out var pointMessage))
        {
            WriteJson(response, 400, JsonSerializer.Serialize(new { message = pointMessage, text }));
            return;
        }

        var result = CurveTables.Rewrite(text, new CurveIdentity(name, start, end), points);
        WriteJson(response, result.Ok ? 200 : 400, JsonSerializer.Serialize(new
        {
            text = result.Text,
            message = result.Message,
            commentsDropped = result.CommentsDropped
        }));
    }

    private static bool TryReadCurveBody(HttpListenerRequest request, HttpListenerResponse response, out string text, out JsonElement root)
    {
        text = "";
        root = default;
        try
        {
            using var buffer = new MemoryStream();
            request.InputStream.CopyTo(buffer);
            if (buffer.Length > ScriptFile.MaxBytes + 4096)
            {
                WriteJson(response, 400, JsonSerializer.Serialize(new { message = "Script is larger than 64 KiB." }));
                return false;
            }

            var json = ScriptFile.DecodeBody(buffer.ToArray());
            using var doc = JsonDocument.Parse(json);
            root = doc.RootElement.Clone();
            text = OptionalString(root, "text") ?? "";
            return true;
        }
        catch (InvalidOperationException ex)
        {
            WriteJson(response, 400, JsonSerializer.Serialize(new { message = ex.Message }));
            return false;
        }
        catch (JsonException)
        {
            response.StatusCode = 400;
            response.Close();
            return false;
        }
    }

    private static bool TryInt(JsonElement root, string name, out int value)
    {
        value = 0;
        if (root.ValueKind != JsonValueKind.Object)
            return false;

        foreach (var property in root.EnumerateObject())
        {
            if (!property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                continue;
            if (property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt32(out value))
                return true;
            return false;
        }

        return false;
    }

    private static bool TryReadPoints(JsonElement root, out List<CurvePoint> points, out string message)
    {
        points = [];
        message = "Each point needs a finite sensor_value and control_value.";
        if (root.ValueKind != JsonValueKind.Object)
            return false;

        JsonElement array = default;
        var found = false;
        foreach (var property in root.EnumerateObject())
        {
            if (!property.Name.Equals("points", StringComparison.OrdinalIgnoreCase))
                continue;
            array = property.Value;
            found = true;
            break;
        }

        if (!found || array.ValueKind != JsonValueKind.Array)
            return false;

        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !TryDouble(item, "sensorValue", out var sensor)
                || !TryDouble(item, "controlValue", out var control))
                return false;
            if (!TryOptionalComment(item, out var comment))
            {
                message = "A point comment cannot contain a line break.";
                return false;
            }

            points.Add(new CurvePoint(sensor, control, comment));
        }

        message = "";
        return true;
    }

    private static bool TryOptionalComment(JsonElement root, out string comment)
    {
        comment = "";
        foreach (var property in root.EnumerateObject())
        {
            if (!property.Name.Equals("comment", StringComparison.OrdinalIgnoreCase))
                continue;
            if (property.Value.ValueKind == JsonValueKind.Null)
                return true;
            if (property.Value.ValueKind != JsonValueKind.String)
                return false;
            comment = property.Value.GetString() ?? "";
            return !comment.Contains('\n') && !comment.Contains('\r');
        }

        return true;
    }

    private static bool TryDouble(JsonElement root, string name, out double value)
    {
        value = 0;
        foreach (var property in root.EnumerateObject())
        {
            if (!property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                continue;
            if (property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetDouble(out value))
                return true;
            return false;
        }

        return false;
    }

    private void HandleScriptRevert(HttpListenerContext context)
    {
        if (!TryLocal(context, out var request, out var response))
            return;

        if (!string.Equals(request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
        {
            response.StatusCode = 405;
            response.Close();
            return;
        }

        var reverted = _scriptEditor.TryRevert(out var statusCode, out var message);
        if (!reverted)
        {
            WriteJson(response, statusCode, JsonSerializer.Serialize(new { message }));
            return;
        }

        WriteScriptSnapshot(response, 200, _scriptEditor.Get(), message);
    }

    private void HandleScriptReload(HttpListenerContext context)
    {
        if (!TryLocal(context, out var request, out var response))
            return;

        if (string.Equals(request.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
        {
            WriteReload(response, 200, _reload.Status().Message);
            return;
        }

        if (!string.Equals(request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
        {
            response.StatusCode = 405;
            response.Close();
            return;
        }

        _scriptEditor.TryBeginReload(out var statusCode, out var message);
        WriteReload(response, statusCode, message);
    }

    private static bool TryLocal(HttpListenerContext context, out HttpListenerRequest request, out HttpListenerResponse response)
    {
        request = context.Request;
        response = context.Response;
        if (ScriptEditor.AllowLocal(request.IsLocal))
            return true;

        response.StatusCode = 403;
        response.Close();
        return false;
    }

    private static bool TryReadScriptText(HttpListenerRequest request, HttpListenerResponse response, out string text)
    {
        text = "";
        try
        {
            using var buffer = new MemoryStream();
            request.InputStream.CopyTo(buffer);
            if (buffer.Length > ScriptFile.MaxBytes + 4096)
            {
                WriteJson(response, 400, JsonSerializer.Serialize(new { message = "Script is larger than 64 KiB." }));
                return false;
            }

            var json = ScriptFile.DecodeBody(buffer.ToArray());
            using var doc = JsonDocument.Parse(json);
            var value = OptionalString(doc.RootElement, "text");
            if (value == null)
            {
                WriteJson(response, 400, JsonSerializer.Serialize(new { message = "Script text is empty." }));
                return false;
            }

            text = value;
            return true;
        }
        catch (InvalidOperationException ex)
        {
            WriteJson(response, 400, JsonSerializer.Serialize(new { message = ex.Message }));
            return false;
        }
        catch (JsonException)
        {
            response.StatusCode = 400;
            response.Close();
            return false;
        }
    }

    private void WriteScriptSnapshot(HttpListenerResponse response, int statusCode, ScriptSnapshot snapshot, string? message)
    {
        WriteJson(response, statusCode, JsonSerializer.Serialize(new
        {
            scriptPath = snapshot.ScriptPath,
            text = snapshot.Text,
            savedHash = snapshot.SavedHash,
            loadedHash = snapshot.LoadedHash,
            loaded = snapshot.Loaded,
            writable = snapshot.Writable,
            message = message ?? snapshot.Message
        }));
    }

    internal const string ScriptPageHtml = """
        <!DOCTYPE html>
        <html lang="en">
        <head>
            <meta charset="UTF-8">
            <meta name="viewport" content="width=device-width, initial-scale=1.0">
            <title>CoolingControl control script</title>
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
            <style>
                html { color-scheme: light; }
                body { font-family: 'Segoe UI', sans-serif; background: #f0f2f5; margin: 0; color: #333; }
                .container { max-width: 1400px; margin: 0 auto; padding: 20px; }
                a { color: #4c51bf; }
                h1 { margin-bottom: 4px; }
                .note { color: #666; }
                .path { font-family: Consolas, monospace; font-size: 13px; }
                .editor { display: flex; align-items: stretch; width: 100%; min-height: 420px; box-sizing: border-box; border: 1px solid #c5cad3; background: #fff; }
                .gutter { flex: 0 0 auto; min-width: 2.6em; overflow: hidden; background: #f4f6f8; color: #5b6470; font-family: Consolas, monospace; font-size: 13px; line-height: 18px; padding: 8px 6px; text-align: right; user-select: none; box-sizing: border-box; white-space: pre; border-right: 1px solid #e2e6ec; }
                .gutter .ln { height: 18px; }
                .gutter .ln.error { background: #f4c7c7; color: #9b1c1c; font-weight: 700; }
                .stack { position: relative; flex: 1 1 auto; min-width: 0; }
                .highlight, #script-text { margin: 0; border: 0; box-sizing: border-box; font-family: Consolas, monospace; font-size: 13px; line-height: 18px; padding: 8px; tab-size: 4; white-space: pre; }
                .highlight { position: absolute; top: 0; left: 0; overflow: hidden; pointer-events: none; color: #333; background: #fff; }
                #script-text { position: relative; display: block; width: 100%; min-height: 420px; resize: vertical; overflow: auto; background: transparent; color: transparent; caret-color: #1f2933; outline: none; }
                #script-text::selection { background: rgba(76, 81, 191, 0.28); color: transparent; }
                #script-text::-moz-selection { background: rgba(76, 81, 191, 0.28); color: transparent; }
                .editor.plain .gutter, .editor.plain .highlight { display: none; }
                .editor.plain { border: 0; background: transparent; }
                .editor.plain #script-text { color: #333; background: #fff; border: 1px solid #c5cad3; caret-color: auto; }
                .tok-comment { color: #3f6b3a; }
                .tok-string { color: #9a3412; }
                .tok-number { color: #1d4ed8; }
                .tok-keyword { color: #6d28d9; font-weight: 600; }
                .tok-operator { color: #334155; }
                .tok-host { color: #0f5f8a; font-weight: 600; }
                .tok-library { color: #0f766e; }
                button { margin: 12px 6px 0 0; }
                #theme-switch { margin: 0 0 0 8px; }
                .message { margin-top: 12px; font-weight: 600; white-space: pre-wrap; }
                .state { margin-top: 8px; }
                .curves { margin-top: 20px; padding: 14px; background: #fff; border: 1px solid #c5cad3; }
                .curves h2 { margin: 0 0 8px; font-size: 18px; }
                .curves table { border-collapse: collapse; margin-top: 8px; }
                .curves th, .curves td { border: 1px solid #d5dae2; padding: 4px 8px; text-align: left; }
                .curves input { width: 8em; font-family: Consolas, monospace; }
                .curves input.comment { width: 18em; }
                .curve-list button { margin: 4px 6px 0 0; }
                .curve-uneditable { color: #9b1c1c; margin-top: 8px; }
                .curve-edit-row { display: flex; flex-wrap: wrap; gap: 16px; align-items: flex-start; margin-top: 8px; }
                .curve-edit-main { flex: 1 1 420px; min-width: 0; }
                .curve-chart-wrap { flex: 1 1 320px; min-width: 260px; }
                #curve-chart { display: block; width: 100%; height: 280px; background: #fbfcfe; border: 1px solid #d5dae2; cursor: crosshair; }
                #curve-point-readout { margin: 8px 0 0; min-height: 1.25em; color: #333; font-variant-numeric: tabular-nums; }
                .curves tr.curve-point-active td { background: #eef2ff; }
                html[data-theme="dark"] { color-scheme: dark; }
                html[data-theme="dark"] body { background: #12151a; color: #e6e8eb; }
                html[data-theme="dark"] a { color: #a5b4fc; }
                html[data-theme="dark"] .note { color: #9aa3ad; }
                html[data-theme="dark"] .path, html[data-theme="dark"] .state, html[data-theme="dark"] .message { color: #e6e8eb; }
                html[data-theme="dark"] .editor { border-color: #3d4654; background: #1c2128; }
                html[data-theme="dark"] .gutter { background: #161b22; color: #9aa3ad; border-right-color: #3d4654; }
                html[data-theme="dark"] .gutter .ln.error { background: #5c2424; color: #fca5a5; }
                html[data-theme="dark"] .highlight { color: #e6e8eb; background: #1c2128; }
                html[data-theme="dark"] #script-text { caret-color: #e6e8eb; }
                html[data-theme="dark"] #script-text::selection { background: rgba(139, 147, 255, 0.35); color: transparent; }
                html[data-theme="dark"] #script-text::-moz-selection { background: rgba(139, 147, 255, 0.35); color: transparent; }
                html[data-theme="dark"] .editor.plain #script-text { color: #e6e8eb; background: #1c2128; border-color: #3d4654; caret-color: #e6e8eb; }
                html[data-theme="dark"] .tok-comment { color: #86c57a; }
                html[data-theme="dark"] .tok-string { color: #e8a87c; }
                html[data-theme="dark"] .tok-number { color: #79b8ff; }
                html[data-theme="dark"] .tok-keyword { color: #c4b5fd; }
                html[data-theme="dark"] .tok-operator { color: #c5cdd6; }
                html[data-theme="dark"] .tok-host { color: #7dd3fc; }
                html[data-theme="dark"] .tok-library { color: #5eead4; }
                html[data-theme="dark"] button { background: #232a33; color: #e6e8eb; border: 1px solid #3d4654; }
                html[data-theme="dark"] button:disabled { opacity: 0.55; }
                html[data-theme="dark"] .curves { background: #1c2128; border-color: #3d4654; }
                html[data-theme="dark"] .curves th, html[data-theme="dark"] .curves td { border-color: #3d4654; }
                html[data-theme="dark"] .curves input { background: #12151a; color: #e6e8eb; border: 1px solid #3d4654; }
                html[data-theme="dark"] .curve-uneditable { color: #fca5a5; }
                html[data-theme="dark"] #curve-chart { background: #1c2128; border-color: #3d4654; }
                html[data-theme="dark"] #curve-point-readout { color: #e6e8eb; }
                html[data-theme="dark"] .curves tr.curve-point-active td { background: #2a3150; }
            </style>
        </head>
        <body>
            <div class="container">
                <p><a href="/">Status</a> · <a href="/config">Hardware config</a> <button type="button" id="theme-switch">Dark</button></p>
                <h1>Control script</h1>
                <p class="note">Save writes the file named by ScriptPath. The running service keeps the previously loaded script until Reload succeeds. A script reload keeps the last fan duties until the new script loads. Control pauses while the script loads.</p>
                <p class="path" id="script-path"></p>
                <p class="state" id="load-state"></p>
                <div class="editor" id="script-editor">
                    <div class="gutter" id="script-gutter" aria-hidden="true"></div>
                    <div class="stack">
                        <pre class="highlight" id="script-highlight" aria-hidden="true"></pre>
                        <textarea id="script-text" spellcheck="false"></textarea>
                    </div>
                </div>
                <div class="curves" id="curve-panel">
                    <h2>Curve tables</h2>
                    <p class="note">Apply changes the editor text. Save and Reload are still required before the service uses it. A control_value may be a percentage or an RPM.</p>
                    <div id="curve-empty" hidden>
                        <p>No curve table was found in this script.</p>
                        <button id="insert-starter" type="button">Insert starter curve</button>
                    </div>
                    <div class="curve-list" id="curve-list"></div>
                    <button id="insert-curve-table" type="button" hidden>Insert curve table</button>
                    <div id="curve-uneditable" class="curve-uneditable"></div>
                    <div id="curve-editor" hidden>
                        <p id="curve-title"></p>
                        <div class="curve-edit-row">
                            <div class="curve-edit-main">
                                <table>
                                    <thead><tr><th>sensor_value</th><th>control_value</th><th>comment</th><th></th></tr></thead>
                                    <tbody id="curve-points"></tbody>
                                </table>
                                <button id="curve-add" type="button">Add point</button>
                                <button id="curve-apply" type="button">Apply</button>
                                <p class="note" id="curve-note"></p>
                            </div>
                            <div class="curve-chart-wrap">
                                <canvas id="curve-chart" width="420" height="280" aria-label="Selected curve"></canvas>
                                <p id="curve-point-readout" class="curve-point-readout" aria-live="polite"></p>
                            </div>
                        </div>
                    </div>
                </div>
                <div>
                    <button id="validate" type="button">Validate</button>
                    <button id="save" type="button">Save</button>
                    <button id="reload" type="button">Reload</button>
                    <button id="save-reload" type="button">Save and reload</button>
                    <button id="revert" type="button">Revert</button>
                </div>
                <div id="message" class="message"></div>
            </div>
            <script>
                let savedText = '';
                let writable = false;
                let reloading = false;
                let reloadTimer = 0;
                let errorLine = 0;
                let highlighting = true;
                const lineHeight = 18;

                const keywords = {
                    'and': 1, 'break': 1, 'do': 1, 'else': 1, 'elseif': 1, 'end': 1, 'false': 1,
                    'for': 1, 'function': 1, 'goto': 1, 'if': 1, 'in': 1, 'local': 1, 'nil': 1,
                    'not': 1, 'or': 1, 'repeat': 1, 'return': 1, 'then': 1, 'true': 1, 'until': 1, 'while': 1
                };
                const hostNames = {
                    'calculate_controls': 1, 'initialize': 1, 'on_start': 1, 'on_stop': 1, 'on_suspend': 1,
                    'on_resume': 1, 'on_power_source_changed': 1, 'on_profile_changed': 1, 'log_debug': 1,
                    'log_information': 1, 'log_error': 1, 'active_profile': 1, 'control_config': 1, 'sensor_config': 1
                };
                const libraryNames = {
                    'require': 1, 'pairs': 1, 'ipairs': 1, 'next': 1, 'type': 1, 'tostring': 1, 'tonumber': 1,
                    'assert': 1, 'error': 1, 'pcall': 1, 'select': 1, 'math': 1, 'string': 1, 'table': 1,
                    'utf8': 1, 'coroutine': 1, 'os': 1
                };

                function setBusy(busy) {
                    reloading = busy;
                    const disabled = busy || !writable;
                    document.getElementById('validate').disabled = busy;
                    document.getElementById('save').disabled = disabled;
                    document.getElementById('reload').disabled = busy;
                    document.getElementById('save-reload').disabled = disabled;
                    document.getElementById('revert').disabled = disabled;
                }

                function showMessage(text) {
                    document.getElementById('message').textContent = text || '';
                }

                function showState(data) {
                    document.getElementById('script-path').textContent = data.scriptPath || '';
                    document.getElementById('load-state').textContent = data.loaded
                        ? 'The running service has loaded this file.'
                        : 'The file on disk differs from the script the service loaded. Reload to apply it.';
                    writable = !!data.writable;
                    setBusy(reloading);
                }

                async function readJson(response) {
                    try { return await response.json(); } catch (error) { return {}; }
                }

                function escapeHtml(text) {
                    return text.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
                }

                function escapeAttr(text) {
                    return escapeHtml(String(text == null ? '' : text)).replace(/"/g, '&quot;');
                }

                function isDigit(ch) { return ch >= '0' && ch <= '9'; }
                function isHex(ch) { return isDigit(ch) || (ch >= 'a' && ch <= 'f') || (ch >= 'A' && ch <= 'F'); }
                function isIdentStart(ch) { return (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || ch === '_'; }
                function isIdent(ch) { return isIdentStart(ch) || isDigit(ch); }

                function readLongBracket(src, start) {
                    if (src.charAt(start) !== '[') return null;
                    let i = start + 1;
                    let eq = 0;
                    while (src.charAt(i) === '=') { eq++; i++; }
                    if (src.charAt(i) !== '[') return null;
                    const close = ']' + '='.repeat(eq) + ']';
                    const from = i + 1;
                    const found = src.indexOf(close, from);
                    return { end: found === -1 ? src.length : found + close.length, closed: found !== -1 };
                }

                function readShortString(src, start) {
                    const quote = src.charAt(start);
                    let i = start + 1;
                    while (i < src.length) {
                        const ch = src.charAt(i);
                        if (ch === '\\') {
                            i += i + 1 < src.length ? 2 : 1;
                            continue;
                        }
                        if (ch === quote) return i + 1;
                        i++;
                    }
                    return src.length;
                }

                function readNumber(src, start) {
                    let i = start;
                    if (src.charAt(i) === '0' && (src.charAt(i + 1) === 'x' || src.charAt(i + 1) === 'X')) {
                        i += 2;
                        let saw = false;
                        while (isHex(src.charAt(i))) { saw = true; i++; }
                        if (src.charAt(i) === '.') {
                            i++;
                            while (isHex(src.charAt(i))) { saw = true; i++; }
                        }
                        if (!saw) return start;
                        if (src.charAt(i) === 'p' || src.charAt(i) === 'P') {
                            let j = i + 1;
                            if (src.charAt(j) === '+' || src.charAt(j) === '-') j++;
                            if (!isDigit(src.charAt(j))) return i;
                            i = j;
                            while (isDigit(src.charAt(i))) i++;
                        }
                        return i;
                    }
                    if (src.charAt(i) === '.') {
                        if (!isDigit(src.charAt(i + 1))) return start;
                        i++;
                        while (isDigit(src.charAt(i))) i++;
                    } else {
                        if (!isDigit(src.charAt(i))) return start;
                        while (isDigit(src.charAt(i))) i++;
                        if (src.charAt(i) === '.' && src.charAt(i + 1) !== '.') {
                            i++;
                            while (isDigit(src.charAt(i))) i++;
                        }
                    }
                    if (src.charAt(i) === 'e' || src.charAt(i) === 'E') {
                        let j = i + 1;
                        if (src.charAt(j) === '+' || src.charAt(j) === '-') j++;
                        if (!isDigit(src.charAt(j))) return i;
                        i = j;
                        while (isDigit(src.charAt(i))) i++;
                    }
                    return i;
                }

                function span(cls, text) {
                    return '<span class="' + cls + '">' + escapeHtml(text) + '</span>';
                }

                function highlightLua(src) {
                    let i = 0;
                    let html = '';
                    if (src.charAt(0) === '#' && src.charAt(1) === '!') {
                        let end = src.indexOf('\n');
                        if (end === -1) end = src.length;
                        html += span('tok-comment', src.slice(0, end));
                        i = end;
                    }
                    while (i < src.length) {
                        const ch = src.charAt(i);
                        if (ch === '-' && src.charAt(i + 1) === '-') {
                            const longComment = readLongBracket(src, i + 2);
                            if (longComment) {
                                html += span('tok-comment', src.slice(i, longComment.end));
                                i = longComment.end;
                                continue;
                            }
                            let end = src.indexOf('\n', i + 2);
                            if (end === -1) end = src.length;
                            html += span('tok-comment', src.slice(i, end));
                            i = end;
                            continue;
                        }
                        if (ch === '"' || ch === "'") {
                            const end = readShortString(src, i);
                            html += span('tok-string', src.slice(i, end));
                            i = end;
                            continue;
                        }
                        if (ch === '[') {
                            const longString = readLongBracket(src, i);
                            if (longString) {
                                html += span('tok-string', src.slice(i, longString.end));
                                i = longString.end;
                                continue;
                            }
                        }
                        if (isDigit(ch) || (ch === '.' && isDigit(src.charAt(i + 1)))) {
                            const end = readNumber(src, i);
                            if (end > i) {
                                html += span('tok-number', src.slice(i, end));
                                i = end;
                                continue;
                            }
                        }
                        if (isIdentStart(ch)) {
                            let end = i + 1;
                            while (end < src.length && isIdent(src.charAt(end))) end++;
                            const name = src.slice(i, end);
                            if (keywords[name]) html += span('tok-keyword', name);
                            else if (hostNames[name]) html += span('tok-host', name);
                            else if (libraryNames[name]) html += span('tok-library', name);
                            else html += escapeHtml(name);
                            i = end;
                            continue;
                        }
                        const three = src.slice(i, i + 3);
                        const two = src.slice(i, i + 2);
                        if (three === '...') {
                            html += span('tok-operator', three);
                            i += 3;
                            continue;
                        }
                        if (two === '..' || two === '::' || two === '==' || two === '~=' || two === '<=' || two === '>=' || two === '<<' || two === '>>' || two === '//') {
                            html += span('tok-operator', two);
                            i += 2;
                            continue;
                        }
                        if ('+-*/%^#&~|<>=(){}[];:,.'.indexOf(ch) !== -1) {
                            html += span('tok-operator', ch);
                            i++;
                            continue;
                        }
                        html += escapeHtml(ch);
                        i++;
                    }
                    if (src.length === 0 || src.charAt(src.length - 1) === '\n') html += '\n';
                    return html;
                }

                function countLines(text) {
                    let lines = 1;
                    for (let i = 0; i < text.length; i++) {
                        if (text.charAt(i) === '\n') lines++;
                    }
                    return lines;
                }

                function renderGutter(text) {
                    const gutter = document.getElementById('script-gutter');
                    const lines = countLines(text);
                    let html = '';
                    for (let n = 1; n <= lines; n++) {
                        html += '<div class="ln' + (n === errorLine ? ' error' : '') + '">' + n + '</div>';
                    }
                    gutter.innerHTML = html;
                }

                function syncSize() {
                    const editor = document.getElementById('script-text');
                    const highlight = document.getElementById('script-highlight');
                    const gutter = document.getElementById('script-gutter');
                    highlight.style.width = editor.clientWidth + 'px';
                    highlight.style.height = editor.clientHeight + 'px';
                    gutter.style.height = editor.clientHeight + 'px';
                }

                function syncScroll() {
                    const editor = document.getElementById('script-text');
                    document.getElementById('script-highlight').scrollTop = editor.scrollTop;
                    document.getElementById('script-highlight').scrollLeft = editor.scrollLeft;
                    document.getElementById('script-gutter').scrollTop = editor.scrollTop;
                }

                function usePlainEditor() {
                    highlighting = false;
                    document.getElementById('script-editor').classList.add('plain');
                }

                function refreshEditor() {
                    const editor = document.getElementById('script-text');
                    if (!highlighting) return;
                    try {
                        document.getElementById('script-highlight').innerHTML = highlightLua(editor.value);
                        renderGutter(editor.value);
                        document.getElementById('script-editor').classList.remove('plain');
                        syncSize();
                        syncScroll();
                    } catch (error) {
                        usePlainEditor();
                    }
                }

                function setErrorLine(line) {
                    errorLine = line || 0;
                    if (highlighting) renderGutter(document.getElementById('script-text').value);
                }

                function clearErrorLine() {
                    if (errorLine) setErrorLine(0);
                }

                function scrollToLine(line) {
                    const editor = document.getElementById('script-text');
                    const top = 8 + (line - 1) * lineHeight;
                    const view = editor.clientHeight;
                    if (top < editor.scrollTop || top + lineHeight > editor.scrollTop + view)
                        editor.scrollTop = Math.max(0, top - Math.floor(view / 3));
                    syncScroll();
                }

                function showValidation(data, responseOk) {
                    if (data.line) {
                        showMessage('Line ' + data.line + ': ' + (data.message || 'Validation failed.'));
                        setErrorLine(data.line);
                        scrollToLine(data.line);
                    } else {
                        showMessage(data.message || (responseOk ? 'The script loads.' : 'Validation failed.'));
                        setErrorLine(0);
                    }
                }

                async function loadScript() {
                    const response = await fetch('/api/script');
                    const data = await readJson(response);
                    if (!response.ok) {
                        showMessage(data.message || 'Could not read the script.');
                        return;
                    }
                    savedText = data.text || '';
                    document.getElementById('script-text').value = savedText;
                    refreshEditor();
                    showState(data);
                    showMessage(data.message);
                    scanCurves();
                }

                async function validateText() {
                    const response = await fetch('/api/script/validate', {
                        method: 'POST',
                        headers: { 'Content-Type': 'application/json' },
                        body: JSON.stringify({ text: document.getElementById('script-text').value })
                    });
                    const data = await readJson(response);
                    showValidation(data, response.ok);
                    return response.ok && data.ok;
                }

                async function saveText() {
                    const response = await fetch('/api/script', {
                        method: 'PUT',
                        headers: { 'Content-Type': 'application/json' },
                        body: JSON.stringify({ text: document.getElementById('script-text').value })
                    });
                    const data = await readJson(response);
                    if (!response.ok) {
                        showMessage(data.message || 'Save failed.');
                        return false;
                    }
                    savedText = data.text || '';
                    showState(data);
                    showMessage(data.message);
                    return true;
                }

                async function startReload() {
                    if (reloading) return false;
                    setBusy(true);
                    try {
                        const response = await fetch('/api/script/reload', { method: 'POST' });
                        const data = await readJson(response);
                        if (data.message) showMessage(data.message);
                        if (response.status !== 202) {
                            setBusy(!!data.running);
                            if (data.running) watchReload();
                            return false;
                        }
                    } catch (error) {
                        setBusy(false);
                        showMessage('Script reload failed to start.');
                        return false;
                    }
                    watchReload();
                    return true;
                }

                async function watchReload() {
                    try {
                        const response = await fetch('/api/script/reload');
                        if (!response.ok) throw new Error('status');
                        const data = await readJson(response);
                        const wasRunning = reloading;
                        setBusy(!!data.running);
                        if (data.message) showMessage(data.message);
                        if (reloading) {
                            if (reloadTimer) clearTimeout(reloadTimer);
                            reloadTimer = setTimeout(watchReload, 1000);
                        } else if (wasRunning) {
                            const scriptResponse = await fetch('/api/script');
                            const script = await readJson(scriptResponse);
                            if (scriptResponse.ok) {
                                showState(script);
                                if (script.message) showMessage(script.message);
                            }
                            if (data.message) showMessage(data.message);
                        }
                    } catch (error) {
                        if (!reloading) return;
                        if (reloadTimer) clearTimeout(reloadTimer);
                        reloadTimer = setTimeout(watchReload, 1000);
                    }
                }

                const editor = document.getElementById('script-text');
                let curveScanTimer = 0;
                let scannedCurves = [];
                let selectedCurve = null;
                let editedPoints = [];
                let lastChartPoints = null;
                let hoveredPointIndex = null;
                let focusedPointIndex = null;
                let chartHitPoints = [];
                const starterCurve = 'local starter_curve = {\n    { sensor_value = 30, control_value = 20 },\n    { sensor_value = 80, control_value = 100 }\n}\n';
                const pointHitRadius = 12;

                function activeChartPointIndex() {
                    if (hoveredPointIndex !== null) return hoveredPointIndex;
                    return focusedPointIndex;
                }

                function formatPointReadout(index, point) {
                    return 'Point ' + (index + 1) + ': sensor_value ' + point.sensorValue + ', control_value ' + point.controlValue;
                }

                function updatePointReadout(points) {
                    const readout = document.getElementById('curve-point-readout');
                    if (!readout) return;
                    const index = activeChartPointIndex();
                    if (index === null || !points || !points[index]) {
                        readout.textContent = '';
                        return;
                    }
                    readout.textContent = formatPointReadout(index, points[index]);
                }

                function highlightPointRow(index) {
                    const rows = document.querySelectorAll('#curve-points tr');
                    rows.forEach(function (row, rowIndex) {
                        row.classList.toggle('curve-point-active', index !== null && rowIndex === index);
                    });
                }

                function nearestChartPoint(x, y) {
                    let best = null;
                    let bestDist = pointHitRadius;
                    chartHitPoints.forEach(function (point) {
                        const dx = point.x - x;
                        const dy = point.y - y;
                        const dist = Math.sqrt(dx * dx + dy * dy);
                        if (dist <= bestDist) {
                            bestDist = dist;
                            best = point.index;
                        }
                    });
                    return best;
                }

                function canvasPointFromEvent(event) {
                    const canvas = document.getElementById('curve-chart');
                    const rect = canvas.getBoundingClientRect();
                    return { x: event.clientX - rect.left, y: event.clientY - rect.top };
                }

                function curveLabel(curve) {
                    const name = curve.name || 'curve';
                    return name + ' (line ' + curve.line + ')';
                }

                function renderCurvePanel() {
                    const editable = scannedCurves.filter(function (curve) { return curve.editable; });
                    const blocked = scannedCurves.filter(function (curve) { return !curve.editable; });
                    document.getElementById('curve-empty').hidden = editable.length > 0;
                    document.getElementById('insert-curve-table').hidden = editable.length === 0;
                    document.getElementById('curve-list').innerHTML = editable.map(function (curve, index) {
                        return '<button type="button" data-curve-index="' + index + '">' + escapeHtml(curveLabel(curve)) + '</button>';
                    }).join('');
                    document.getElementById('curve-uneditable').textContent = blocked.map(function (curve) {
                        return curveLabel(curve) + ': ' + (curve.reason || 'This table is not editable.');
                    }).join('\n');
                    if (selectedCurve) {
                        const still = editable.find(function (curve) {
                            return curve.start === selectedCurve.start && curve.end === selectedCurve.end && curve.name === selectedCurve.name;
                        });
                        if (!still) {
                            selectedCurve = null;
                            lastChartPoints = null;
                            hoveredPointIndex = null;
                            focusedPointIndex = null;
                            chartHitPoints = [];
                            updatePointReadout(null);
                            document.getElementById('curve-editor').hidden = true;
                        } else {
                            drawCurveChart();
                        }
                    }
                }

                function renderPointEditor() {
                    const body = document.getElementById('curve-points');
                    body.innerHTML = editedPoints.map(function (point, index) {
                        return '<tr><td><input data-point="' + index + '" data-field="sensor" value="' + escapeAttr(point.sensorValue) + '"></td>' +
                            '<td><input data-point="' + index + '" data-field="control" value="' + escapeAttr(point.controlValue) + '"></td>' +
                            '<td><input class="comment" data-point="' + index + '" data-field="comment" value="' + escapeAttr(point.comment || '') + '"></td>' +
                            '<td><button type="button" data-remove="' + index + '"' + (editedPoints.length <= 2 ? ' disabled' : '') + '>Remove</button></td></tr>';
                    }).join('');
                    document.getElementById('curve-note').textContent = '';
                    drawCurveChart();
                }

                function openCurve(curve) {
                    selectedCurve = curve;
                    editedPoints = (curve.points || []).map(function (point) {
                        return { sensorValue: point.sensorValue, controlValue: point.controlValue, comment: point.comment || '' };
                    });
                    lastChartPoints = null;
                    hoveredPointIndex = null;
                    focusedPointIndex = null;
                    chartHitPoints = [];
                    document.getElementById('curve-title').textContent = curveLabel(curve);
                    document.getElementById('curve-editor').hidden = false;
                    renderPointEditor();
                }

                function readEditedPoints() {
                    const inputs = document.querySelectorAll('#curve-points input');
                    const points = editedPoints.map(function (point) {
                        return { sensorValue: point.sensorValue, controlValue: point.controlValue, comment: point.comment || '' };
                    });
                    inputs.forEach(function (input) {
                        const index = Number(input.getAttribute('data-point'));
                        const field = input.getAttribute('data-field');
                        if (field === 'comment') points[index].comment = input.value;
                        else if (field === 'sensor') points[index].sensorValue = Number(input.value);
                        else points[index].controlValue = Number(input.value);
                    });
                    return points;
                }

                function chartPointsFromFields() {
                    const points = readEditedPoints();
                    for (let i = 0; i < points.length; i++) {
                        if (!isFinite(points[i].sensorValue) || !isFinite(points[i].controlValue)) return null;
                        if (i > 0 && points[i].sensorValue <= points[i - 1].sensorValue) return null;
                    }
                    return points.length >= 2 ? points : null;
                }

                function drawCurveChart() {
                    const canvas = document.getElementById('curve-chart');
                    if (!canvas || !selectedCurve) return;
                    const valid = chartPointsFromFields();
                    if (valid) lastChartPoints = valid;
                    const points = lastChartPoints;
                    const ctx = canvas.getContext('2d');
                    const width = canvas.clientWidth || canvas.width;
                    const height = canvas.clientHeight || canvas.height;
                    const ratio = window.devicePixelRatio || 1;
                    const bufferWidth = Math.max(1, Math.round(width * ratio));
                    const bufferHeight = Math.max(1, Math.round(height * ratio));
                    if (canvas.width !== bufferWidth) canvas.width = bufferWidth;
                    if (canvas.height !== bufferHeight) canvas.height = bufferHeight;
                    ctx.setTransform(ratio, 0, 0, ratio, 0, 0);
                    ctx.clearRect(0, 0, width, height);
                    if (!points) {
                        chartHitPoints = [];
                        updatePointReadout(null);
                        highlightPointRow(null);
                        return;
                    }
                    if (hoveredPointIndex !== null && hoveredPointIndex >= points.length)
                        hoveredPointIndex = null;
                    if (focusedPointIndex !== null && focusedPointIndex >= points.length)
                        focusedPointIndex = null;

                    const titleFont = '16px Segoe UI, sans-serif';
                    const tickFont = '14px Segoe UI, sans-serif';
                    const tickMark = 6;
                    let minX = points[0].sensorValue;
                    let maxX = points[points.length - 1].sensorValue;
                    let minY = points[0].controlValue;
                    let maxY = points[0].controlValue;
                    let allNonNegative = true;
                    points.forEach(function (point) {
                        if (point.controlValue < minY) minY = point.controlValue;
                        if (point.controlValue > maxY) maxY = point.controlValue;
                        if (point.controlValue < 0) allNonNegative = false;
                    });
                    if (allNonNegative) minY = Math.min(minY, 0);
                    if (maxX === minX) { minX -= 1; maxX += 1; }
                    if (maxY === minY) { minY -= 1; maxY += 1; }
                    const xPad = (maxX - minX) * 0.08;
                    const yPad = (maxY - minY) * 0.08;
                    minX -= xPad;
                    maxX += xPad;
                    minY -= allNonNegative && minY === 0 ? 0 : yPad;
                    maxY += yPad;

                    const xTicks = [];
                    points.forEach(function (point) {
                        if (xTicks.indexOf(point.sensorValue) < 0) xTicks.push(point.sensorValue);
                    });
                    const yTicks = [];
                    function addYTick(value) {
                        if (yTicks.indexOf(value) < 0) yTicks.push(value);
                    }
                    if (allNonNegative) addYTick(0);
                    points.forEach(function (point) { addYTick(point.controlValue); });
                    yTicks.sort(function (a, b) { return a - b; });

                    ctx.font = tickFont;
                    let longestYTick = 0;
                    yTicks.forEach(function (value) {
                        longestYTick = Math.max(longestYTick, ctx.measureText(String(value)).width);
                    });
                    const lastXWidth = ctx.measureText(String(xTicks[xTicks.length - 1])).width;
                    const pad = {
                        left: Math.ceil(10 + 16 + 8 + longestYTick + 8 + tickMark),
                        right: Math.max(16, Math.ceil(lastXWidth / 2) + 8),
                        top: 18,
                        bottom: tickMark + 6 + 16 + 8 + 16 + 8
                    };
                    if (pad.left + pad.right > width - 40)
                        pad.right = Math.max(8, width - pad.left - 40);

                    function xOf(value) {
                        return pad.left + (value - minX) / (maxX - minX) * (width - pad.left - pad.right);
                    }
                    function yOf(value) {
                        return height - pad.bottom - (value - minY) / (maxY - minY) * (height - pad.top - pad.bottom);
                    }
                    function keepFittedLabels(ticks, overlaps) {
                        if (ticks.length <= 2) return ticks.slice();
                        const kept = [ticks[0]];
                        for (let i = 1; i < ticks.length - 1; i++) {
                            if (!overlaps(ticks[i], kept[kept.length - 1]) && !overlaps(ticks[i], ticks[ticks.length - 1]))
                                kept.push(ticks[i]);
                        }
                        kept.push(ticks[ticks.length - 1]);
                        return kept;
                    }

                    const plotLeft = pad.left;
                    const plotRight = width - pad.right;
                    const plotTop = pad.top;
                    const plotBottom = height - pad.bottom;
                    const darkChart = currentTheme() === 'dark';
                    const chartAxis = darkChart ? '#6d7684' : '#c5cad3';
                    const chartLine = darkChart ? '#9aa3ff' : '#4c51bf';
                    const chartGuide = darkChart ? '#7a8490' : '#b0b8c4';
                    const chartActiveStroke = darkChart ? '#e6e8eb' : '#1f2933';

                    ctx.strokeStyle = '#e4e8ee';
                    if (darkChart) ctx.strokeStyle = '#3d4654';
                    ctx.lineWidth = 1;
                    xTicks.forEach(function (value) {
                        const x = xOf(value);
                        ctx.beginPath();
                        ctx.moveTo(x, plotTop);
                        ctx.lineTo(x, plotBottom);
                        ctx.stroke();
                    });
                    yTicks.forEach(function (value) {
                        const y = yOf(value);
                        ctx.beginPath();
                        ctx.moveTo(plotLeft, y);
                        ctx.lineTo(plotRight, y);
                        ctx.stroke();
                    });

                    ctx.strokeStyle = chartAxis;
                    ctx.beginPath();
                    ctx.moveTo(plotLeft, plotTop);
                    ctx.lineTo(plotLeft, plotBottom);
                    ctx.lineTo(plotRight, plotBottom);
                    ctx.stroke();
                    xTicks.forEach(function (value) {
                        const x = xOf(value);
                        ctx.beginPath();
                        ctx.moveTo(x, plotBottom);
                        ctx.lineTo(x, plotBottom + tickMark);
                        ctx.stroke();
                    });
                    yTicks.forEach(function (value) {
                        const y = yOf(value);
                        ctx.beginPath();
                        ctx.moveTo(plotLeft - tickMark, y);
                        ctx.lineTo(plotLeft, y);
                        ctx.stroke();
                    });

                    ctx.fillStyle = '#5b6470';
                    if (darkChart) ctx.fillStyle = '#9aa3ad';
                    ctx.font = titleFont;
                    ctx.textAlign = 'center';
                    ctx.textBaseline = 'alphabetic';
                    ctx.fillText('sensor_value', (plotLeft + plotRight) / 2, height - 8);
                    ctx.save();
                    ctx.translate(12, (plotTop + plotBottom) / 2);
                    ctx.rotate(-Math.PI / 2);
                    ctx.fillText('control_value', 0, 0);
                    ctx.restore();

                    ctx.fillStyle = '#333';
                    if (darkChart) ctx.fillStyle = '#e6e8eb';
                    ctx.font = tickFont;
                    ctx.textBaseline = 'top';
                    const xLabels = keepFittedLabels(xTicks, function (a, b) {
                        const gap = 8;
                        return Math.abs(xOf(a) - xOf(b)) < (ctx.measureText(String(a)).width + ctx.measureText(String(b)).width) / 2 + gap;
                    });
                    xLabels.forEach(function (value, index) {
                        const text = String(value);
                        const textWidth = ctx.measureText(text).width;
                        let x = xOf(value);
                        ctx.textAlign = 'center';
                        if (index === 0) {
                            x = Math.max(plotLeft, x);
                            if (x - textWidth / 2 < 4) {
                                ctx.textAlign = 'left';
                                x = Math.max(4, plotLeft - 2);
                            }
                        } else if (index === xLabels.length - 1) {
                            x = Math.min(plotRight, x);
                            if (x + textWidth / 2 > width - 4) {
                                ctx.textAlign = 'right';
                                x = Math.min(width - 4, plotRight + 2);
                            }
                        }
                        ctx.fillText(text, x, plotBottom + tickMark + 4);
                    });
                    ctx.textAlign = 'right';
                    ctx.textBaseline = 'middle';
                    const yLabels = keepFittedLabels(yTicks, function (a, b) {
                        return Math.abs(yOf(a) - yOf(b)) < 16;
                    });
                    yLabels.forEach(function (value) {
                        ctx.fillText(String(value), plotLeft - tickMark - 6, yOf(value));
                    });

                    ctx.strokeStyle = chartLine;
                    ctx.lineWidth = 2;
                    ctx.beginPath();
                    ctx.moveTo(xOf(minX), yOf(points[0].controlValue));
                    ctx.lineTo(xOf(points[0].sensorValue), yOf(points[0].controlValue));
                    for (let i = 1; i < points.length; i++)
                        ctx.lineTo(xOf(points[i].sensorValue), yOf(points[i].controlValue));
                    ctx.lineTo(xOf(maxX), yOf(points[points.length - 1].controlValue));
                    ctx.stroke();

                    const activeIndex = activeChartPointIndex();
                    chartHitPoints = points.map(function (point, index) {
                        return {
                            index: index,
                            x: xOf(point.sensorValue),
                            y: yOf(point.controlValue),
                            sensorValue: point.sensorValue,
                            controlValue: point.controlValue
                        };
                    });

                    chartHitPoints.forEach(function (point) {
                        const active = point.index === activeIndex;
                        ctx.strokeStyle = active ? chartLine : chartGuide;
                        ctx.lineWidth = active ? 1.5 : 1;
                        ctx.setLineDash(active ? [] : [3, 3]);
                        ctx.beginPath();
                        ctx.moveTo(point.x, point.y);
                        ctx.lineTo(point.x, plotBottom);
                        ctx.moveTo(point.x, point.y);
                        ctx.lineTo(plotLeft, point.y);
                        ctx.stroke();
                    });
                    ctx.setLineDash([]);

                    chartHitPoints.forEach(function (point) {
                        const active = point.index === activeIndex;
                        ctx.beginPath();
                        ctx.arc(point.x, point.y, active ? 6 : 4, 0, Math.PI * 2);
                        ctx.fillStyle = chartLine;
                        ctx.fill();
                        if (active) {
                            ctx.strokeStyle = chartActiveStroke;
                            ctx.lineWidth = 2;
                            ctx.stroke();
                        }
                    });

                    updatePointReadout(points);
                    highlightPointRow(activeIndex);
                }

                async function scanCurves() {
                    try {
                        const response = await fetch('/api/script/curves', {
                            method: 'POST',
                            headers: { 'Content-Type': 'application/json' },
                            body: JSON.stringify({ text: document.getElementById('script-text').value })
                        });
                        const data = await readJson(response);
                        scannedCurves = response.ok ? (data.curves || []) : [];
                    } catch (error) {
                        scannedCurves = [];
                    }
                    renderCurvePanel();
                }

                function scheduleCurveScan() {
                    if (curveScanTimer) clearTimeout(curveScanTimer);
                    curveScanTimer = setTimeout(scanCurves, 250);
                }

                async function applyCurve() {
                    if (!selectedCurve) return;
                    const points = readEditedPoints();
                    const response = await fetch('/api/script/curves/rewrite', {
                        method: 'POST',
                        headers: { 'Content-Type': 'application/json' },
                        body: JSON.stringify({
                            text: document.getElementById('script-text').value,
                            name: selectedCurve.name,
                            start: selectedCurve.start,
                            end: selectedCurve.end,
                            points: points.map(function (point) {
                                return { sensorValue: point.sensorValue, controlValue: point.controlValue, comment: point.comment || '' };
                            })
                        })
                    });
                    const data = await readJson(response);
                    if (!response.ok) {
                        showMessage(data.message || 'The curve was not rewritten.');
                        return;
                    }
                    editor.value = data.text || editor.value;
                    refreshEditor();
                    showMessage(data.message || 'The curve was updated in the editor text. Save and Reload are still required.');
                    await scanCurves();
                    const editable = scannedCurves.filter(function (curve) { return curve.editable; });
                    const again = editable.find(function (curve) { return curve.name === selectedCurve.name; }) || editable[0];
                    if (again) openCurve(again);
                }

                editor.addEventListener('input', function () {
                    clearErrorLine();
                    refreshEditor();
                    scheduleCurveScan();
                });
                editor.addEventListener('scroll', syncScroll);
                if (window.ResizeObserver)
                    new ResizeObserver(function () { syncSize(); syncScroll(); }).observe(editor);
                window.addEventListener('resize', function () { syncSize(); syncScroll(); });

                document.getElementById('validate').addEventListener('click', function () {
                    if (reloading) return;
                    validateText();
                });
                document.getElementById('save').addEventListener('click', function () {
                    if (reloading || !writable) return;
                    saveText();
                });
                document.getElementById('reload').addEventListener('click', function () {
                    if (reloading) return;
                    startReload();
                });
                document.getElementById('save-reload').addEventListener('click', async function () {
                    if (reloading || !writable) return;
                    if (!await validateText()) return;
                    if (!await saveText()) return;
                    await startReload();
                });
                document.getElementById('revert').addEventListener('click', async function () {
                    if (reloading || !writable) return;
                    if (editor.value !== savedText) {
                        editor.value = savedText;
                        refreshEditor();
                        scanCurves();
                        showMessage('Restored the text from the file on disk. The running service still has the previously loaded script until Reload succeeds.');
                        return;
                    }
                    const response = await fetch('/api/script/revert', { method: 'POST' });
                    const data = await readJson(response);
                    if (!response.ok) {
                        showMessage(data.message || 'Revert failed.');
                        return;
                    }
                    savedText = data.text || '';
                    editor.value = savedText;
                    refreshEditor();
                    scanCurves();
                    showState(data);
                    showMessage(data.message);
                });

                document.getElementById('curve-list').addEventListener('click', function (event) {
                    const button = event.target.closest('button[data-curve-index]');
                    if (!button) return;
                    const editable = scannedCurves.filter(function (curve) { return curve.editable; });
                    const curve = editable[Number(button.getAttribute('data-curve-index'))];
                    if (curve) openCurve(curve);
                });
                document.getElementById('curve-points').addEventListener('click', function (event) {
                    const button = event.target.closest('button[data-remove]');
                    if (!button || editedPoints.length <= 2) return;
                    editedPoints = readEditedPoints();
                    editedPoints.splice(Number(button.getAttribute('data-remove')), 1);
                    renderPointEditor();
                });
                document.getElementById('curve-points').addEventListener('input', function () {
                    editedPoints = readEditedPoints();
                    drawCurveChart();
                });
                document.getElementById('curve-points').addEventListener('focusin', function (event) {
                    const input = event.target.closest('input[data-point]');
                    if (!input) return;
                    focusedPointIndex = Number(input.getAttribute('data-point'));
                    hoveredPointIndex = null;
                    drawCurveChart();
                });
                document.getElementById('curve-points').addEventListener('focusout', function () {
                    setTimeout(function () {
                        const active = document.activeElement;
                        const table = document.getElementById('curve-points');
                        if (active && table && table.contains(active)) return;
                        focusedPointIndex = null;
                        drawCurveChart();
                    }, 0);
                });
                document.getElementById('curve-chart').addEventListener('mousemove', function (event) {
                    const pos = canvasPointFromEvent(event);
                    const index = nearestChartPoint(pos.x, pos.y);
                    if (hoveredPointIndex === index) return;
                    hoveredPointIndex = index;
                    drawCurveChart();
                });
                document.getElementById('curve-chart').addEventListener('mouseleave', function () {
                    if (hoveredPointIndex === null) return;
                    hoveredPointIndex = null;
                    drawCurveChart();
                });
                document.getElementById('curve-chart').addEventListener('click', function (event) {
                    const pos = canvasPointFromEvent(event);
                    const index = nearestChartPoint(pos.x, pos.y);
                    if (index === null) return;
                    focusedPointIndex = index;
                    highlightPointRow(index);
                    const input = document.querySelector('#curve-points input[data-point="' + index + '"][data-field="sensor"]');
                    if (input) input.focus();
                    drawCurveChart();
                });
                window.addEventListener('resize', function () { drawCurveChart(); });
                document.getElementById('curve-add').addEventListener('click', function () {
                    if (!selectedCurve) return;
                    editedPoints = readEditedPoints();
                    const last = editedPoints[editedPoints.length - 1] || { sensorValue: 0, controlValue: 0 };
                    editedPoints.push({ sensorValue: last.sensorValue + 1, controlValue: last.controlValue, comment: '' });
                    renderPointEditor();
                });
                document.getElementById('curve-apply').addEventListener('click', function () {
                    applyCurve();
                });
                function utf8Length(text) {
                    return new TextEncoder().encode(text).length;
                }

                function skipLuaCommentOrString(src, i) {
                    const ch = src.charAt(i);
                    if (ch === '-' && src.charAt(i + 1) === '-') {
                        const longComment = readLongBracket(src, i + 2);
                        if (longComment) return longComment.end;
                        const end = src.indexOf('\n', i + 2);
                        return end === -1 ? src.length : end;
                    }
                    if (ch === '"' || ch === "'") return readShortString(src, i);
                    if (ch === '[') {
                        const longString = readLongBracket(src, i);
                        if (longString) return longString.end;
                    }
                    return i;
                }

                function luaIdentifiers(src) {
                    const names = {};
                    let i = 0;
                    if (src.charAt(0) === '#' && src.charAt(1) === '!') {
                        const end = src.indexOf('\n');
                        i = end === -1 ? src.length : end + 1;
                    }
                    while (i < src.length) {
                        const skipped = skipLuaCommentOrString(src, i);
                        if (skipped !== i) {
                            i = skipped;
                            continue;
                        }
                        if (isIdentStart(src.charAt(i))) {
                            let end = i + 1;
                            while (end < src.length && isIdent(src.charAt(end))) end++;
                            names[src.slice(i, end)] = true;
                            i = end;
                            continue;
                        }
                        i++;
                    }
                    return names;
                }

                function nextStarterName(src) {
                    const used = luaIdentifiers(src);
                    if (!used.starter_curve) return 'starter_curve';
                    let n = 2;
                    while (used['starter_curve_' + n]) n++;
                    return 'starter_curve_' + n;
                }

                function starterCurveText(name) {
                    if (name === 'starter_curve') return starterCurve;
                    return 'local ' + name + ' = {\n    { sensor_value = 30, control_value = 20 },\n    { sensor_value = 80, control_value = 100 }\n}\n';
                }

                function lastLineCommentEnd(src, after) {
                    let i = after;
                    while (i < src.length && (src.charAt(i) === ' ' || src.charAt(i) === '\t')) i++;
                    if (src.charAt(i) === ',') {
                        i++;
                        while (i < src.length && (src.charAt(i) === ' ' || src.charAt(i) === '\t')) i++;
                    }
                    if (src.charAt(i) !== '-' || src.charAt(i + 1) !== '-') return after;
                    const end = src.indexOf('\n', i);
                    if (end === -1) return src.length;
                    return src.charAt(end - 1) === '\r' ? end - 1 : end;
                }

                function luaBraceDepth(src, index) {
                    let depth = 0;
                    let i = 0;
                    if (src.charAt(0) === '#' && src.charAt(1) === '!') {
                        const end = src.indexOf('\n');
                        i = end === -1 ? src.length : end + 1;
                    }
                    const stop = Math.min(index, src.length);
                    while (i < stop) {
                        const skipped = skipLuaCommentOrString(src, i);
                        if (skipped !== i) {
                            i = skipped;
                            continue;
                        }
                        const ch = src.charAt(i);
                        if (ch === '{') depth++;
                        else if (ch === '}') depth = Math.max(0, depth - 1);
                        i++;
                    }
                    return depth;
                }

                function advanceToTopLevel(src, index) {
                    let depth = luaBraceDepth(src, index);
                    let i = index;
                    while (i < src.length && depth > 0) {
                        const skipped = skipLuaCommentOrString(src, i);
                        if (skipped !== i) {
                            i = skipped;
                            continue;
                        }
                        const ch = src.charAt(i);
                        if (ch === '{') depth++;
                        else if (ch === '}') depth = Math.max(0, depth - 1);
                        i++;
                    }
                    return lastLineCommentEnd(src, i);
                }

                function insertionAfterLastCurve(src) {
                    if (!scannedCurves.length) return -1;
                    let last = scannedCurves[0];
                    scannedCurves.forEach(function (curve) {
                        if (curve.end > last.end || (curve.end === last.end && curve.start > last.start)) last = curve;
                    });
                    let at = lastLineCommentEnd(src, last.end);
                    if (luaBraceDepth(src, at) > 0) at = advanceToTopLevel(src, at);
                    if (src.charAt(at) === '\r') at++;
                    if (src.charAt(at) === '\n') at++;
                    return at;
                }

                function insertCurveIntoText(current, block) {
                    if (scannedCurves.length === 0) {
                        if (current.length === 0) return block;
                        return block + (current.charAt(0) === '\n' ? '' : '\n') + current;
                    }
                    const at = insertionAfterLastCurve(current);
                    let insertion = block;
                    if (at > 0 && current.charAt(at - 1) !== '\n') insertion = '\n' + insertion;
                    return current.slice(0, at) + insertion + current.slice(at);
                }

                async function insertCurveTable() {
                    if (curveScanTimer) {
                        clearTimeout(curveScanTimer);
                        curveScanTimer = 0;
                    }
                    await scanCurves();
                    const current = editor.value || '';
                    const name = nextStarterName(current);
                    const next = insertCurveIntoText(current, starterCurveText(name));
                    if (utf8Length(next) > 64 * 1024) {
                        showMessage('The insert was refused because the script would be larger than 64 KiB.');
                        return;
                    }
                    editor.value = next;
                    refreshEditor();
                    await scanCurves();
                    const opened = scannedCurves.find(function (curve) {
                        return curve.editable && curve.name === name;
                    });
                    if (opened) openCurve(opened);
                    showMessage('Inserted ' + name + ' in the editor text. calculate_controls was left unchanged. Save and Reload are still required.');
                }

                document.getElementById('insert-starter').addEventListener('click', function () {
                    insertCurveTable();
                });
                document.getElementById('insert-curve-table').addEventListener('click', function () {
                    insertCurveTable();
                });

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
                        drawCurveChart();
                    });
                }

                refreshEditor();
                loadScript().then(watchReload);
            </script>
        </body>
        </html>
        """;
}
