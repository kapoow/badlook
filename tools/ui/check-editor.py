"""Exercise the bundled editor and its actual CSP in a disposable headless browser."""
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from threading import Thread
import shutil
import subprocess
import tempfile

source = Path(__file__).resolve().parents[2] / "src/Badlook.UI/Editor"
browser = shutil.which("google-chrome") or shutil.which("chromium") or (
    r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"
)


class Probe(BaseHTTPRequestHandler):
    requests = []

    def do_GET(self):
        self.requests.append(self.path)
        self.send_response(204)
        self.end_headers()


with (tempfile.TemporaryDirectory(prefix="badlook-editor-", ignore_cleanup_errors=True) as directory,
      ThreadingHTTPServer(("127.0.0.1", 0), Probe) as server):
    Thread(target=server.serve_forever, daemon=True).start()
    root = Path(directory)
    editor = shutil.copytree(source, root / "editor")
    page = editor / "editor.html"
    page.write_text(page.read_text(encoding="utf-8").replace(
        "</body>", '<script src="check.js"></script></body>'), encoding="utf-8")
    (editor / "check.js").write_text("""
        const body = document.querySelector('#editor');
        const quote = '<blockquote><b>Hello</b><a href="https://example.org">site</a>' +
            '<img src="http://127.0.0.1:PORT/image"><a href="file:///absent">local</a>' +
            '<span style="color:red">text</span><form><input></form></blockquote>';
        for (const html of [quote, '<div>Forward</div>' + quote, '<div>Draft</div>' + quote]) {
            badlook.setHtml(html);
            const saved = badlook.flush();
            badlook.setHtml(saved);
            if (!body.textContent.includes('Hello') || !body.querySelector('blockquote') ||
                !body.querySelector('a[href="https://example.org"]') ||
                body.querySelector('img,form,input,[style],[href^="file:"]') ||
                saved.includes('127.0.0.1') || saved.includes('file:///')) throw Error('unsafe editor output');
        }
        badlook.focus();
        const clipboard = new DataTransfer();
        clipboard.setData('text/html', quote.replace('Hello', 'Pasted'));
        body.dispatchEvent(new ClipboardEvent('paste', { clipboardData: clipboard, bubbles: true, cancelable: true }));
        // Squire reads the clipboard asynchronously.
        setTimeout(() => {
            if (!body.textContent.includes('Pasted') || body.querySelector('img,form,input,[href^="file:"]'))
                throw Error('paste failed');
            document.execCommand('insertText', false, 'typed');
            const snapshot = JSON.parse(badlook.read());
            if (!snapshot.html.includes('typed') || snapshot.sequence < 1) throw Error('missing snapshot');
            const pending = badlook.flush();
            if (!pending.includes('typed')) throw Error('missing pending text');
            badlook.setHtml(pending, 17);
            if (JSON.parse(badlook.read()).session !== 17) throw Error('wrong session');
            if (!body.textContent.includes('typed')) throw Error('restore failed');
            document.title = 'Badlook editor passed';
        }, 100);
    """.replace("PORT", str(server.server_port)), encoding="utf-8")
    result = subprocess.run([browser, "--headless", "--disable-background-networking", "--no-first-run",
                             "--user-data-dir=" + str(root / "profile"), "--virtual-time-budget=1000", "--dump-dom", page.as_uri()],
                            capture_output=True, timeout=45, check=True)
    server.shutdown()
    if Probe.requests:
        raise SystemExit("Editor requested a remote resource")
    if b"<title>Badlook editor passed</title>" not in result.stdout:
        raise SystemExit("Editor policy or draft round trip failed: " +
                         result.stdout.decode(errors="replace")[-1500:])
    print("Editor policy and draft round trip passed.")
