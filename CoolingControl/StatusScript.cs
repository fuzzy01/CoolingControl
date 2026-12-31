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

    private const string ScriptPageHtml = """
        <!DOCTYPE html>
        <html lang="en">
        <head>
            <meta charset="UTF-8">
            <meta name="viewport" content="width=device-width, initial-scale=1.0">
            <title>CoolingControl control script</title>
            <style>
                body { font-family: 'Segoe UI', sans-serif; background: #f0f2f5; margin: 0; color: #333; }
                .container { max-width: 1100px; margin: 0 auto; padding: 20px; }
                a { color: #4c51bf; }
                h1 { margin-bottom: 4px; }
                .note { color: #666; }
                .path { font-family: Consolas, monospace; font-size: 13px; }
                textarea { width: 100%; min-height: 420px; box-sizing: border-box; font-family: Consolas, monospace; font-size: 13px; padding: 8px; }
                button { margin: 12px 6px 0 0; }
                .message { margin-top: 12px; font-weight: 600; white-space: pre-wrap; }
                .state { margin-top: 8px; }
            </style>
        </head>
        <body>
            <div class="container">
                <p><a href="/">Status</a> · <a href="/config">Hardware config</a></p>
                <h1>Control script</h1>
                <p class="note">Save writes the file named by ScriptPath. The running service keeps the previously loaded script until Reload succeeds. A script reload keeps the last fan duties until the new script loads. Control pauses while the script loads.</p>
                <p class="path" id="script-path"></p>
                <p class="state" id="load-state"></p>
                <textarea id="script-text" spellcheck="false"></textarea>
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

                async function loadScript() {
                    const response = await fetch('/api/script');
                    const data = await readJson(response);
                    if (!response.ok) {
                        showMessage(data.message || 'Could not read the script.');
                        return;
                    }
                    savedText = data.text || '';
                    document.getElementById('script-text').value = savedText;
                    showState(data);
                    showMessage(data.message);
                }

                async function validateText() {
                    const response = await fetch('/api/script/validate', {
                        method: 'POST',
                        headers: { 'Content-Type': 'application/json' },
                        body: JSON.stringify({ text: document.getElementById('script-text').value })
                    });
                    const data = await readJson(response);
                    if (data.line)
                        showMessage('Line ' + data.line + ': ' + (data.message || 'Validation failed.'));
                    else
                        showMessage(data.message || (response.ok ? 'The script loads.' : 'Validation failed.'));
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
                    const editor = document.getElementById('script-text');
                    if (editor.value !== savedText) {
                        editor.value = savedText;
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
                    showState(data);
                    showMessage(data.message);
                });

                loadScript().then(watchReload);
            </script>
        </body>
        </html>
        """;
}
