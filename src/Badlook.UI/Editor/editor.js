// Bridge between the Squire editor and HtmlEditor.cs.
// Host -> page: HtmlEditor calls window.badlook.* through ExecuteScriptAsync.
// Page -> host: JSON messages through window.chrome.webview.postMessage.
(() => {
    const post = (type, data) => {
        const webview = window.chrome && window.chrome.webview;
        if (webview) {
            webview.postMessage(JSON.stringify({ type, ...data }));
        }
    };

    const editor = new Squire(document.getElementById('editor'), {
        blockTag: 'DIV',
    });

    // Changes are reported a moment after typing pauses, and at once when the editor loses focus
    let changeTimer = 0;
    let changed = false;
    const reportChange = () => {
        clearTimeout(changeTimer);
        if (changed) {
            changed = false;
            post('changed', { html: editor.getHTML() });
        }
    };
    editor.addEventListener('input', () => {
        changed = true;
        clearTimeout(changeTimer);
        changeTimer = setTimeout(reportChange, 250);
    });
    editor.addEventListener('blur', reportChange);

    let lastFormat = '';
    const reportFormat = () => {
        const format = {
            bold: editor.hasFormat('B'),
            italic: editor.hasFormat('I'),
            underline: editor.hasFormat('U'),
            unorderedList: editor.hasFormat('UL'),
            orderedList: editor.hasFormat('OL'),
            link: editor.hasFormat('A'),
        };
        const key = JSON.stringify(format);
        if (key !== lastFormat) {
            lastFormat = key;
            post('format', format);
        }
    };
    editor.addEventListener('pathChange', reportFormat);
    editor.addEventListener('select', reportFormat);
    editor.addEventListener('cursor', reportFormat);

    // Lets the host give the native view focus (see LinuxWebKit.cs) and activate the draft
    editor.addEventListener('focus', () => post('focus', {}));
    document.addEventListener('pointerdown', () => post('focus', {}), true);

    document.addEventListener('keydown', (e) => {
        const ctrl = e.ctrlKey || e.metaKey;
        // Keys typed here never reach Avalonia, so the composer's shortcuts are passed on
        if (e.key === 'Enter' && ctrl) {
            e.preventDefault();
            reportChange();
            post('shortcut', { key: 'send' });
        } else if (e.key === 'Escape') {
            post('shortcut', { key: 'escape' });
        } else if (e.key === 'F5' || (ctrl && (e.key === 'r' || e.key === 'R'))) {
            // Reloading would lose the draft
            e.preventDefault();
        }
    }, true);

    // Dropped files would open in place of the editor
    const hasFiles = (e) => e.dataTransfer && Array.from(e.dataTransfer.types || []).includes('Files');
    document.addEventListener('dragover', (e) => { if (hasFiles(e)) e.preventDefault(); }, true);
    document.addEventListener('drop', (e) => { if (hasFiles(e)) e.preventDefault(); }, true);

    const commands = {
        bold: () => editor.hasFormat('B') ? editor.removeBold() : editor.bold(),
        italic: () => editor.hasFormat('I') ? editor.removeItalic() : editor.italic(),
        underline: () => editor.hasFormat('U') ? editor.removeUnderline() : editor.underline(),
        unorderedList: () => editor.hasFormat('UL') ? editor.removeList() : editor.makeUnorderedList(),
        orderedList: () => editor.hasFormat('OL') ? editor.removeList() : editor.makeOrderedList(),
        quote: () => editor.increaseQuoteLevel(),
        unquote: () => editor.decreaseQuoteLevel(),
        removeLink: () => editor.removeLink(),
        clearFormatting: () => editor.removeAllFormatting(),
    };

    window.badlook = {
        command(name) {
            const run = commands[name];
            if (run) {
                run();
                editor.focus();
            }
        },
        makeLink(url) {
            editor.makeLink(url);
            editor.focus();

            // Squire leaves the link selected. Continue typing outside the anchor.
            const range = editor.getSelection();
            const end = range.endContainer;
            const link = (end.nodeType === Node.TEXT_NODE ? end.parentElement : end).closest('a');
            if (link) {
                range.setEndAfter(link);
            }
            range.collapse(false);
            editor.setSelection(range);
        },
        // The text under the cursor, offered as a link's address
        selectedLink() {
            let node = editor.getSelection().startContainer;
            while (node && node.nodeName !== 'A') {
                node = node.parentNode;
            }
            return node ? node.getAttribute('href') || '' : '';
        },
        setHtml(html) {
            clearTimeout(changeTimer);
            changed = false;
            editor.setHTML(html);
        },
        // Reports pending changes now and returns the HTML
        flush() {
            reportChange();
            return editor.getHTML();
        },
        focus() {
            editor.focus();
        },
    };

    post('ready', {});
})();
