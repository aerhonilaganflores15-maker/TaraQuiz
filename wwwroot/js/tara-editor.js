(function () {
    let savedRange = null;
    let activeEditor = null;
    let activeTitle = null;
    let activeDotNet = null;
    let activeScroller = null;
    let dirtyTimer = null;
    let typingSnapTimer = null;

    let undoStack = [];
    let redoStack = [];
    let isApplyingHistory = false;

    let activeTable = null;
    let activeCell = null;
    let tblMenuOpen = false;

    function isInsideEditor(node) {
        if (!activeEditor || !node) return false;
        return node === activeEditor || activeEditor.contains(node);
    }

    function saveSel() {
        const sel = window.getSelection();
        if (!sel || sel.rangeCount === 0) return;
        const r = sel.getRangeAt(0);
        if (isInsideEditor(r.commonAncestorContainer)) {
            savedRange = r.cloneRange();
        }
        updateTableContext(r.commonAncestorContainer);
    }

    function restoreSel() {
        if (!activeEditor) return;
        activeEditor.focus();
        if (!savedRange) {
            const r = document.createRange();
            r.selectNodeContents(activeEditor);
            r.collapse(false);
            savedRange = r;
        }
        const sel = window.getSelection();
        if (sel) {
            sel.removeAllRanges();
            sel.addRange(savedRange);
        }
    }

    function captureSnapshot() {
        if (!activeEditor) return null;
        return {
            title: activeTitle ? (activeTitle.textContent || '') : '',
            html: activeEditor.innerHTML || ''
        };
    }

    function pushHistory(force) {
        if (isApplyingHistory || !activeEditor) return;
        const snap = captureSnapshot();
        if (!snap) return;
        const top = undoStack[undoStack.length - 1];
        if (!force && top && top.title === snap.title && top.html === snap.html) return;
        if (top && top.title === snap.title && top.html === snap.html) return;
        undoStack.push(snap);
        if (undoStack.length > 80) undoStack.shift();
        redoStack = [];
    }

    function scheduleSnap() {
        clearTimeout(typingSnapTimer);
        typingSnapTimer = setTimeout(() => {
            pushHistory(false);
            notifyState();
        }, 420);
    }

    function notifyState() {
        if (!activeDotNet) return;
        try {
            const st = window.taraEditor.queryState();
            activeDotNet.invokeMethodAsync(
                'OnEditorSelectionChange',
                st.bold, st.italic, st.underline, st.strike, st.ul, st.ol, st.block,
                undoStack.length > 1, redoStack.length > 0
            );
        } catch { }
    }

    function scheduleDirty() {
        if (!activeDotNet) return;
        clearTimeout(dirtyTimer);
        dirtyTimer = setTimeout(() => {
            try { activeDotNet.invokeMethodAsync('OnEditorContentDirtyAsync'); } catch { }
        }, 900);
    }

    function getTblEls() {
        return {
            ctl: document.getElementById('rv-tbl-ctl'),
            menu: document.getElementById('rv-tbl-menu')
        };
    }

    function hideTableControls() {
        tblMenuOpen = false;
        const { ctl, menu } = getTblEls();
        if (ctl) ctl.style.display = 'none';
        if (menu) menu.style.display = 'none';
    }

    function positionTableControls() {
        const { ctl, menu } = getTblEls();
        if (!ctl || !activeTable || !activeEditor || !activeEditor.contains(activeTable)) {
            hideTableControls();
            return;
        }
        const host = activeScroller || activeEditor.parentElement;
        if (!host) return;
        const tRect = activeTable.getBoundingClientRect();
        const hRect = host.getBoundingClientRect();
        const top = (tRect.top - hRect.top) + host.scrollTop - 30;
        const left = (tRect.left - hRect.left) + host.scrollLeft + (tRect.width / 2);
        ctl.style.display = 'flex';
        ctl.style.top = Math.max(8, top) + 'px';
        ctl.style.left = Math.max(40, left) + 'px';
        if (menu) menu.style.display = tblMenuOpen ? 'flex' : 'none';
    }

    function updateTableContext(node) {
        const el = node && node.nodeType === 1 ? node : node?.parentElement;
        const cell = el ? el.closest('td,th') : null;
        const tbl = cell ? cell.closest('table') : null;
        if (tbl && activeEditor && activeEditor.contains(tbl)) {
            if (activeTable !== tbl) tblMenuOpen = false;
            activeTable = tbl;
            activeCell = cell;
            positionTableControls();
        } else {
            activeTable = null;
            activeCell = null;
            hideTableControls();
        }
    }

    function htmlToInlineMd(node) {
        if (!node) return '';
        if (node.nodeType === 3) {
            return (node.nodeValue || '').replace(/\u00A0/g, ' ');
        }
        if (node.nodeType !== 1) return '';
        const tag = node.tagName.toUpperCase();
        if (tag === 'BR') return '\n';
        let inner = '';
        for (const ch of node.childNodes) {
            inner += htmlToInlineMd(ch);
        }
        if (tag === 'STRONG' || tag === 'B') {
            const t = inner.trim();
            return t ? `**${t}**` : '';
        }
        if (tag === 'EM' || tag === 'I') {
            const t = inner.trim();
            return t ? `*${t}*` : '';
        }
        if (tag === 'U') {
            const t = inner.trim();
            return t ? `__${t}__` : '';
        }
        if (tag === 'S' || tag === 'DEL' || tag === 'STRIKE') {
            const t = inner.trim();
            return t ? `~~${t}~~` : '';
        }
        if (tag === 'CODE') {
            const t = (node.textContent || '').replace(/\u00A0/g, ' ').trim();
            return t ? `\`${t}\`` : '';
        }
        if (tag === 'SPAN' && node.classList.contains('rv-cite')) {
            return inner;
        }
        return inner;
    }

    function preToMd(preEl) {
        const lang = (preEl.getAttribute('data-lang') || '').trim();
        const code = (preEl.textContent || '').replace(/\u00A0/g, ' ').replace(/\r\n/g, '\n').trim();
        if (!code) return '';
        return '```' + lang + '\n' + code + '\n```';
    }

    function tableToMd(tableEl) {
        const rows = Array.from(tableEl.querySelectorAll('tr'));
        if (rows.length === 0) return '';
        const parsed = rows.map(r => Array.from(r.querySelectorAll('th,td')).map(c => htmlToInlineMd(c).replace(/\|/g, '/').replace(/\n+/g, ' ').trim()));
        const colCount = Math.max(...parsed.map(r => r.length), 1);
        const norm = parsed.map(r => {
            const out = r.slice();
            while (out.length < colCount) out.push('');
            return out;
        });
        const lines = [];
        lines.push('| ' + norm[0].join(' | ') + ' |');
        lines.push('| ' + norm[0].map(() => '---').join(' | ') + ' |');
        for (let i = 1; i < norm.length; i++) {
            lines.push('| ' + norm[i].join(' | ') + ' |');
        }
        return lines.join('\n');
    }

    function liNodesToMd(nodes) {
        let out = '';
        for (const ch of nodes) {
            if (ch.nodeType === 3) {
                out += (ch.nodeValue || '').replace(/\u00A0/g, ' ');
                continue;
            }
            if (ch.nodeType !== 1) continue;
            const t = ch.tagName.toUpperCase();
            if (t === 'BR') {
                out += '\n';
            } else if (t === 'PRE') {
                const blk = preToMd(ch);
                if (blk) out += '\n' + blk + '\n';
            } else if ((t === 'DIV' && ch.classList.contains('rv-takeaways')) || (t === 'BLOCKQUOTE' && !ch.classList.contains('rv-ed-tip'))) {
                const qLines = htmlToInlineMd(ch).split('\n').map(x => x.trim()).filter(Boolean);
                if (qLines.length) out += '\n' + qLines.map(x => '> ' + x.replace(/^>\s*/, '')).join('\n') + '\n';
            } else if (t === 'TABLE') {
                const tbl = tableToMd(ch);
                if (tbl) out += '\n' + tbl + '\n';
            } else if (t === 'DIV' && ch.classList.contains('tq-table-wrap')) {
                const innerTbl = ch.querySelector('table');
                if (innerTbl) out += '\n' + tableToMd(innerTbl) + '\n';
            } else if (t === 'DIV' || t === 'P') {
                const inner = liNodesToMd(ch.childNodes).trim();
                if (inner) out += '\n' + inner + '\n';
            } else {
                out += htmlToInlineMd(ch);
            }
        }
        return out.replace(/\n{3,}/g, '\n\n');
    }

    function figureToAsset(figEl) {
        const img = figEl.querySelector('img');
        if (!img) return null;
        const src = img.getAttribute('src') || '';
        const m = src.match(/^data:([^;]+);base64,(.+)$/i);
        if (!m) return null;
        const capEl = figEl.querySelector('figcaption');
        const caption = capEl ? (capEl.textContent || '').trim() : (img.getAttribute('alt') || '');
        return {
            refId: figEl.getAttribute('data-ref') || ('ed-' + Math.random().toString(36).slice(2, 8)),
            caption: caption,
            mimeType: m[1],
            base64Data: m[2]
        };
    }

    function stripSectionPrefix(text) {
        return (text || '').replace(/^[A-Z]\.\s+/, '').replace(/^\d+\.\s+/, '').trim();
    }

    function onGlobalDocClick(e) {
        const ctl = document.getElementById('rv-tbl-ctl');
        if (ctl && ctl.contains(e.target)) return;
        const menu = document.getElementById('rv-tbl-menu');
        if (tblMenuOpen) {
            tblMenuOpen = false;
            if (menu) menu.style.display = 'none';
        }
        if (activeEditor && !activeEditor.contains(e.target)) {
            if (!e.target.closest('.rv-ed-toolbar')) {
                hideTableControls();
            }
        }
    }

    window.taraEditor = {
        init: function (titleId, editorId, titleText, bodyHtml, dotNetRef) {
            activeTitle = document.getElementById(titleId);
            activeEditor = document.getElementById(editorId);
            activeScroller = document.getElementById('rv-reader-scroll');
            activeDotNet = dotNetRef;
            savedRange = null;
            activeTable = null;
            activeCell = null;
            tblMenuOpen = false;
            undoStack = [];
            redoStack = [];

            if (activeTitle) {
                activeTitle.textContent = titleText || '';
                activeTitle.oninput = () => { scheduleSnap(); scheduleDirty(); };
                activeTitle.onkeydown = (e) => {
                    if (e.key === 'Enter') {
                        e.preventDefault();
                        if (activeEditor) activeEditor.focus();
                    }
                    if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 's') {
                        e.preventDefault();
                        try { activeDotNet.invokeMethodAsync('SaveFromShortcutAsync'); } catch { }
                    }
                };
            }
            if (!activeEditor) return;
            activeEditor.innerHTML = bodyHtml || '<p><br></p>';
            pushHistory(true);
            notifyState();

            if (!window.__taraEditorGlobalBound) {
                window.__taraEditorGlobalBound = true;
                document.addEventListener('mousedown', onGlobalDocClick, true);
                window.addEventListener('resize', positionTableControls);
            }
            if (activeScroller) {
                activeScroller.onscroll = () => positionTableControls();
            }

            activeEditor.onkeyup = () => { saveSel(); notifyState(); };
            activeEditor.onmouseup = () => { saveSel(); notifyState(); };
            activeEditor.oninput = () => { saveSel(); scheduleSnap(); scheduleDirty(); };
            activeEditor.onkeydown = (e) => {
                if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 's') {
                    e.preventDefault();
                    try { activeDotNet.invokeMethodAsync('SaveFromShortcutAsync'); } catch { }
                    return;
                }
                if ((e.ctrlKey || e.metaKey) && !e.shiftKey && e.key.toLowerCase() === 'z') {
                    e.preventDefault();
                    window.taraEditor.undo();
                    return;
                }
                if ((e.ctrlKey || e.metaKey) && (e.key.toLowerCase() === 'y' || (e.shiftKey && e.key.toLowerCase() === 'z'))) {
                    e.preventDefault();
                    window.taraEditor.redo();
                    return;
                }
                if (e.key === 'Tab') {
                    const td = window.getSelection()?.anchorNode?.parentElement?.closest('td,th');
                    if (td) {
                        e.preventDefault();
                        const cells = Array.from(td.closest('table').querySelectorAll('th,td'));
                        const idx = cells.indexOf(td);
                        const next = e.shiftKey ? cells[idx - 1] : cells[idx + 1];
                        if (next) {
                            const r = document.createRange();
                            r.selectNodeContents(next);
                            const sel = window.getSelection();
                            sel.removeAllRanges();
                            sel.addRange(r);
                            saveSel();
                        }
                    }
                }
            };
        },

        queryState: function () {
            let block = 'Text';
            try {
                const sel = window.getSelection();
                const node = sel?.anchorNode;
                const el = node && node.nodeType === 1 ? node : node?.parentElement;
                if (el?.closest('.rv-ed-tip')) block = 'Exam Tip';
                else if (el?.closest('.rv-takeaways')) block = 'Callout';
                else {
                    const val = (document.queryCommandValue('formatBlock') || '').toLowerCase();
                    if (val.includes('h1')) block = 'Title';
                    else if (val.includes('h2')) block = 'Heading';
                    else if (val.includes('h3')) block = 'Subheading';
                    else if (val.includes('blockquote')) block = 'Callout';
                }
            } catch { }
            return {
                bold: !!document.queryCommandState('bold'),
                italic: !!document.queryCommandState('italic'),
                underline: !!document.queryCommandState('underline'),
                strike: !!document.queryCommandState('strikeThrough'),
                ul: !!document.queryCommandState('insertUnorderedList'),
                ol: !!document.queryCommandState('insertOrderedList'),
                block: block
            };
        },

        undo: function () {
            if (undoStack.length <= 1 || !activeEditor) return;
            pushHistory(false);
            const cur = undoStack.pop();
            redoStack.push(cur);
            const prev = undoStack[undoStack.length - 1];
            isApplyingHistory = true;
            if (activeTitle && prev.title !== undefined) activeTitle.textContent = prev.title;
            activeEditor.innerHTML = prev.html;
            isApplyingHistory = false;
            hideTableControls();
            notifyState();
            scheduleDirty();
        },

        redo: function () {
            if (redoStack.length === 0 || !activeEditor) return;
            const next = redoStack.pop();
            undoStack.push(next);
            isApplyingHistory = true;
            if (activeTitle && next.title !== undefined) activeTitle.textContent = next.title;
            activeEditor.innerHTML = next.html;
            isApplyingHistory = false;
            hideTableControls();
            notifyState();
            scheduleDirty();
        },

        exec: function (cmd, val) {
            pushHistory(true);
            restoreSel();
            if (cmd === 'formatBlock') {
                document.execCommand('formatBlock', false, '<' + val + '>');
            } else {
                document.execCommand(cmd, false, val || null);
            }
            saveSel();
            pushHistory(true);
            notifyState();
            scheduleDirty();
        },

        insertCallout: function (kind) {
            pushHistory(true);
            restoreSel();
            const sel = window.getSelection();
            const txt = sel ? sel.toString().trim() : '';
            let html = '';
            if (kind === 'tip') {
                const body = (txt || 'Remember this key rule for exams.').replace(/</g, '&lt;').replace(/>/g, '&gt;');
                html = '<blockquote class="rv-ed-tip"><strong>Exam tip:</strong> ' + body + '</blockquote><p><br></p>';
            } else {
                const body = (txt || 'Example or highlighted note...').replace(/</g, '&lt;').replace(/>/g, '&gt;');
                html = '<div class="rv-takeaways" style="margin:8px 0;">' + body + '</div><p><br></p>';
            }
            document.execCommand('insertHTML', false, html);
            saveSel();
            pushHistory(true);
            notifyState();
            scheduleDirty();
        },

        getSelectedText: function () {
            saveSel();
            const sel = window.getSelection();
            return sel ? sel.toString().trim() : '';
        },

        insertEquation: function (expr) {
            if (!expr || !expr.trim()) return;
            pushHistory(true);
            restoreSel();
            const clean = expr.trim().replace(/</g, '&lt;').replace(/>/g, '&gt;');
            const html = '<code class="tq-inline-code rv-eq-chip">' + clean + '</code>&nbsp;';
            document.execCommand('insertHTML', false, html);
            saveSel();
            pushHistory(true);
            notifyState();
            scheduleDirty();
        },

        insertAtInput: function (inputId, token) {
            const el = document.getElementById(inputId);
            if (!el) return token || '';
            const start = typeof el.selectionStart === 'number' ? el.selectionStart : el.value.length;
            const end = typeof el.selectionEnd === 'number' ? el.selectionEnd : el.value.length;
            const v = el.value || '';
            const next = v.slice(0, start) + token + v.slice(end);
            el.value = next;
            const pos = start + token.length;
            el.focus();
            try { el.setSelectionRange(pos, pos); } catch { }
            return next;
        },

        insertTable: function (rows, cols) {
            pushHistory(true);
            restoreSel();
            rows = rows || 3;
            cols = cols || 3;
            let html = '<div class="tq-table-wrap"><table class="tq-table"><thead><tr>';
            for (let c = 0; c < cols; c++) html += '<th>Header ' + (c + 1) + '</th>';
            html += '</tr></thead><tbody>';
            for (let r = 1; r < rows; r++) {
                html += '<tr>';
                for (let c = 0; c < cols; c++) html += '<td>Cell</td>';
                html += '</tr>';
            }
            html += '</tbody></table></div><p><br></p>';
            document.execCommand('insertHTML', false, html);
            saveSel();
            const tbls = activeEditor ? activeEditor.querySelectorAll('table') : [];
            if (tbls.length > 0) {
                const lastTbl = tbls[tbls.length - 1];
                const firstCell = lastTbl.querySelector('th,td');
                if (firstCell) {
                    activeTable = lastTbl;
                    activeCell = firstCell;
                    positionTableControls();
                }
            }
            pushHistory(true);
            notifyState();
            scheduleDirty();
        },

        toggleTableMenu: function () {
            if (!activeTable) return;
            tblMenuOpen = !tblMenuOpen;
            positionTableControls();
        },

        tableAction: function (action) {
            if (!activeTable || !activeEditor || !activeEditor.contains(activeTable)) return;
            pushHistory(true);
            const tbl = activeTable;
            const cell = activeCell || tbl.querySelector('td,th');
            const row = cell ? cell.closest('tr') : tbl.querySelector('tr');
            const rowsAll = Array.from(tbl.querySelectorAll('tr'));
            const colIdx = (cell && row) ? Array.from(row.children).indexOf(cell) : 0;

            if (action === 'deleteTable') {
                const wrap = tbl.closest('.tq-table-wrap');
                if (wrap) wrap.remove();
                else tbl.remove();
                activeTable = null;
                activeCell = null;
                hideTableControls();
            } else if (action === 'insertAbove' || action === 'insertBelow') {
                if (row) {
                    const colCount = Math.max(row.children.length, 1);
                    const newTr = document.createElement('tr');
                    for (let i = 0; i < colCount; i++) {
                        const td = document.createElement('td');
                        td.innerHTML = 'Cell';
                        newTr.appendChild(td);
                    }
                    const tbody = tbl.querySelector('tbody') || tbl;
                    if (row.parentElement?.tagName === 'THEAD') {
                        tbody.insertBefore(newTr, tbody.firstChild);
                    } else if (action === 'insertAbove') {
                        row.parentElement.insertBefore(newTr, row);
                    } else {
                        row.parentElement.insertBefore(newTr, row.nextSibling);
                    }
                    activeCell = newTr.children[Math.min(colIdx, colCount - 1)] || newTr.firstElementChild;
                }
            } else if (action === 'insertLeft' || action === 'insertRight') {
                const insertOffset = action === 'insertRight' ? 1 : 0;
                for (const tr of rowsAll) {
                    const isHead = tr.parentElement?.tagName === 'THEAD';
                    const el = document.createElement(isHead ? 'th' : 'td');
                    el.innerHTML = isHead ? 'Header' : 'Cell';
                    const target = tr.children[colIdx + insertOffset] || null;
                    tr.insertBefore(el, target);
                }
            } else if (action === 'deleteRow') {
                if (rowsAll.length <= 1) {
                    const wrap = tbl.closest('.tq-table-wrap');
                    if (wrap) wrap.remove(); else tbl.remove();
                    activeTable = null;
                    activeCell = null;
                    hideTableControls();
                } else if (row) {
                    const nextRow = row.nextElementSibling || row.previousElementSibling;
                    row.remove();
                    activeCell = nextRow ? (nextRow.children[0] || null) : tbl.querySelector('td,th');
                }
            } else if (action === 'deleteCol') {
                const colCount = row ? row.children.length : 1;
                if (colCount <= 1) {
                    const wrap = tbl.closest('.tq-table-wrap');
                    if (wrap) wrap.remove(); else tbl.remove();
                    activeTable = null;
                    activeCell = null;
                    hideTableControls();
                } else {
                    for (const tr of rowsAll) {
                        if (tr.children[colIdx]) tr.children[colIdx].remove();
                    }
                    const firstRow = tbl.querySelector('tr');
                    activeCell = firstRow ? (firstRow.children[Math.max(0, colIdx - 1)] || null) : null;
                }
            }

            tblMenuOpen = false;
            if (activeTable) positionTableControls();
            pushHistory(true);
            notifyState();
            scheduleDirty();
        },

        insertImage: function (dataUrl, caption) {
            pushHistory(true);
            restoreSel();
            const safeSrc = (dataUrl || '').replace(/"/g, '&quot;');
            const safeCap = (caption || 'Figure').replace(/</g, '&lt;').replace(/>/g, '&gt;');
            const html = '<figure class="rv-fig-card rv-ed-fig" contenteditable="false"><img src="' + safeSrc + '" alt="' + safeCap + '" /><figcaption contenteditable="true">' + safeCap + '</figcaption></figure><p><br></p>';
            document.execCommand('insertHTML', false, html);
            saveSel();
            pushHistory(true);
            notifyState();
            scheduleDirty();
        },

        addSection: function () {
            if (!activeEditor) return;
            pushHistory(true);
            const secHtml = '<h2>New Section</h2><p>Write key concepts or notes here...</p><ul><li><strong>Key Term</strong>: Definition or explanation</li></ul>';
            activeEditor.insertAdjacentHTML('beforeend', secHtml);
            const h2s = activeEditor.querySelectorAll('h2');
            const last = h2s[h2s.length - 1];
            if (last) {
                const r = document.createRange();
                r.selectNodeContents(last);
                const sel = window.getSelection();
                sel.removeAllRanges();
                sel.addRange(r);
                last.scrollIntoView({ behavior: 'smooth', block: 'center' });
                saveSel();
            }
            pushHistory(true);
            notifyState();
            scheduleDirty();
        },

        serialize: function (titleId, editorId) {
            const tEl = document.getElementById(titleId);
            const eEl = document.getElementById(editorId);
            const title = tEl ? (tEl.textContent || '').trim() : '';
            if (!eEl) return { title, overview: '', sections: [] };

            const overviewParts = [];
            const sections = [];
            let cur = null;

            function ensureSection() {
                if (!cur) {
                    cur = { topic: 'Key Points', summaryParts: [], keyPoints: [], takeaways: [], figures: [] };
                    sections.push(cur);
                }
            }

            function appendSummary(text) {
                if (!text || !text.trim()) return;
                if (!cur) overviewParts.push(text.trim());
                else cur.summaryParts.push(text.trim());
            }

            function processBlock(node) {
                if (node.nodeType === 3) {
                    const tx = (node.nodeValue || '').trim();
                    if (tx) appendSummary(tx);
                    return;
                }
                if (node.nodeType !== 1) return;
                const tag = node.tagName.toUpperCase();

                if (tag === 'H1' || tag === 'H2' || tag === 'H4') {
                    const topic = stripSectionPrefix(node.textContent || '');
                    if (topic) {
                        cur = { topic: topic, summaryParts: [], keyPoints: [], takeaways: [], figures: [] };
                        sections.push(cur);
                    }
                    return;
                }
                if (tag === 'H3') {
                    const sub = htmlToInlineMd(node).trim();
                    if (sub) appendSummary('### ' + sub);
                    return;
                }
                if ((tag === 'BLOCKQUOTE' && node.classList.contains('rv-ed-tip')) || (tag === 'DIV' && node.classList.contains('rv-ed-tip'))) {
                    const cleaned = htmlToInlineMd(node).replace(/^(\*\*)?Exam tip:?(\*\*)?\s*/i, '').trim();
                    if (cleaned) {
                        ensureSection();
                        for (const ln of cleaned.split('\n')) {
                            const t = ln.trim();
                            if (t) cur.takeaways.push(t);
                        }
                    }
                    return;
                }
                if ((tag === 'DIV' && node.classList.contains('rv-takeaways')) || tag === 'BLOCKQUOTE') {
                    const qLines = htmlToInlineMd(node).split('\n').map(x => x.trim()).filter(Boolean);
                    if (qLines.length) appendSummary(qLines.map(x => '> ' + x.replace(/^>\s*/, '')).join('\n'));
                    return;
                }
                if (tag === 'FIGURE') {
                    const asset = figureToAsset(node);
                    if (asset) {
                        ensureSection();
                        cur.figures.push(asset);
                    }
                    return;
                }
                if (tag === 'PRE') {
                    const blk = preToMd(node);
                    if (blk) appendSummary(blk);
                    return;
                }
                if (tag === 'TABLE') {
                    const md = tableToMd(node);
                    if (md) appendSummary(md);
                    return;
                }
                if (tag === 'DIV' && node.classList.contains('tq-table-wrap')) {
                    const tbl = node.querySelector('table');
                    if (tbl) {
                        const md = tableToMd(tbl);
                        if (md) appendSummary(md);
                    }
                    return;
                }
                if (tag === 'UL' || tag === 'OL') {
                    ensureSection();
                    const isOrd = tag === 'OL';
                    const lis = Array.from(node.querySelectorAll(':scope > li'));
                    if (isOrd) {
                        const ordLines = lis.map((li, idx) => `${idx + 1}. ${liNodesToMd(li.childNodes).trim()}`).filter(Boolean);
                        if (ordLines.length) appendSummary(ordLines.join('\n'));
                    } else {
                        for (const li of lis) {
                            const boldChild = li.querySelector(':scope > b, :scope > strong');
                            let term = '';
                            let detail = '';
                            if (boldChild && li.firstChild === boldChild) {
                                term = (boldChild.textContent || '').replace(/[:\s]+$/, '').trim();
                                const rest = Array.from(li.childNodes).filter(n => n !== boldChild);
                                detail = liNodesToMd(rest).replace(/^[:\s-]+/, '').trim();
                            } else {
                                const md = liNodesToMd(li.childNodes).trim();
                                const colonIdx = md.indexOf(':');
                                if (colonIdx > 1 && colonIdx < 48 && !md.slice(0, colonIdx).includes('\n')) {
                                    term = md.slice(0, colonIdx).replace(/\*\*/g, '').trim();
                                    detail = md.slice(colonIdx + 1).trim();
                                } else {
                                    detail = md;
                                }
                            }
                            if (term || detail) cur.keyPoints.push({ term, detail });
                        }
                    }
                    return;
                }
                if (tag === 'P' || tag === 'DIV') {
                    const hasBlockChild = Array.from(node.children || []).some(ch => {
                        const ct = ch.tagName.toUpperCase();
                        return ['P','DIV','H1','H2','H3','H4','UL','OL','TABLE','PRE','FIGURE','BLOCKQUOTE'].includes(ct);
                    });
                    if (hasBlockChild) {
                        for (const ch of node.childNodes) {
                            processBlock(ch);
                        }
                        return;
                    }
                    const txt = htmlToInlineMd(node).trim();
                    if (txt && txt !== '\n') appendSummary(txt);
                    return;
                }
                const fallback = htmlToInlineMd(node).trim();
                if (fallback) appendSummary(fallback);
            }

            for (const ch of eEl.childNodes) {
                processBlock(ch);
            }

            return {
                title: title,
                overview: overviewParts.join('\n\n'),
                sections: sections.map(s => ({
                    topic: s.topic,
                    summary: s.summaryParts.join('\n\n'),
                    keyPoints: s.keyPoints,
                    takeaways: s.takeaways,
                    figures: s.figures.length ? s.figures : null
                }))
            };
        }
    };

    window.taraTutorScroll = function (id) {
        const el = document.getElementById(id);
        if (!el) return;
        requestAnimationFrame(() => {
            el.scrollTop = el.scrollHeight;
        });
    };
})();
