namespace QBox.Desktop.Notes;

/// <summary>
/// 100% 离线、零外部依赖的速记双视图编辑器前端（HTML + CSS + JS）：
/// - 排版视图（WYSIWYG）：flomo 无符号所见即所得 + Typora 行首/行内快捷触发 + 5 色高亮自由开关/清除 + 手打 #标签 实时着色；
/// - Obsidian 源码视图（Source）：逐行结构化富语法高亮 + 内置 Ctrl+Z/Ctrl+Y 撤回栈 + 工具栏同步状态灯；
/// - #标签 联想菜单交由 WPF 顶层 Popup 按光标像素坐标渲染，彻底避免被 WebView2 视口裁剪。
/// </summary>
internal static class NoteEditorHtml
{
    public const string Document = """
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8" />
<style>
:root {
  --bg: #FFFFFF;
  --ink: #2C2520;
  --muted: #8C7E74;
  --accent: #B85D3B;
  --border: #E5DCD3;
  --result: #F4EDE6;
  --selected: #F7E8E1;
  --hl-yellow: #FFEC99;
  --hl-green: #D3F9D8;
  --hl-blue: #D0EBFF;
  --hl-pink: #FFD6E7;
  --hl-purple: #E5DBFF;
  --code-bg: #F7F2EC;
  --font-size: 13.5px;
  --min-h: 66px;
}
* { box-sizing: border-box; }
html, body {
  margin: 0;
  padding: 0;
  background: var(--bg);
  color: var(--ink);
  font-family: "Microsoft YaHei UI", "Segoe UI", sans-serif;
  font-size: var(--font-size);
  line-height: 1.62;
  overflow-x: hidden;
  -webkit-font-smoothing: antialiased;
}
::-webkit-scrollbar { width: 6px; height: 6px; }
::-webkit-scrollbar-track { background: transparent; }
::-webkit-scrollbar-thumb { background: var(--border); border-radius: 3px; }
::-webkit-scrollbar-thumb:hover { background: var(--muted); }

body:not(.scrollable) #root {
  max-height: 100vh;
  overflow: clip;
}
#root {
  position: relative;
  width: 100%;
  min-height: var(--min-h);
}
.editor {
  width: 100%;
  min-height: var(--min-h);
  padding: 2px 4px 4px 4px;
  outline: none;
  word-break: break-word;
  white-space: pre-wrap;
  caret-color: var(--accent);
}
.editor[data-empty="true"]::before {
  content: "随便记点什么...";
  position: absolute;
  left: 4px;
  top: 2px;
  color: var(--muted);
  opacity: 0.65;
  pointer-events: none;
}
.hidden { display: none !important; }

/* 5 色荧光高亮统一配色 */
mark, mark[data-hl="yellow"] { background: var(--hl-yellow); color: inherit; padding: 0 2px; border-radius: 3px; }
mark[data-hl="green"] { background: var(--hl-green); }
mark[data-hl="blue"] { background: var(--hl-blue); }
mark[data-hl="pink"] { background: var(--hl-pink); }
mark[data-hl="purple"] { background: var(--hl-purple); }

/* ==================== 排版视图（WYSIWYG）样式 ==================== */
#wysiwyg p, #wysiwyg div { margin: 0 0 4px 0; }
#wysiwyg h1 { font-size: 1.38em; font-weight: 700; margin: 4px 0 6px 0; line-height: 1.4; }
#wysiwyg h2 { font-size: 1.22em; font-weight: 700; margin: 4px 0 5px 0; line-height: 1.45; }
#wysiwyg h3 { font-size: 1.08em; font-weight: 600; margin: 3px 0 4px 0; line-height: 1.5; }
#wysiwyg blockquote {
  margin: 3px 0 5px 0;
  padding: 2px 8px 2px 10px;
  border-left: 3px solid var(--accent);
  color: var(--muted);
  background: color-mix(in srgb, var(--result) 55%, transparent);
  border-radius: 0 4px 4px 0;
}
#wysiwyg ul, #wysiwyg ol { margin: 2px 0 5px 0; padding-left: 20px; }
#wysiwyg li { margin: 1px 0; }
#wysiwyg hr {
  border: none;
  border-top: 1px solid var(--border);
  margin: 8px 0;
}
#wysiwyg code {
  font-family: Consolas, "Cascadia Mono", monospace;
  font-size: 0.9em;
  background: var(--result);
  padding: 1px 5px;
  border-radius: 4px;
}
#wysiwyg pre.code-block {
  margin: 4px 0 6px 0;
  padding: 7px 10px;
  min-height: 34px;
  background: var(--code-bg);
  border: 1px solid var(--border);
  border-radius: 7px;
  font-family: Consolas, "Cascadia Mono", monospace;
  font-size: 12.5px;
  line-height: 1.5;
  white-space: pre-wrap;
  overflow-x: auto;
}
#wysiwyg pre.code-block code {
  display: block;
  background: transparent;
  padding: 0;
  font-size: inherit;
}
#wysiwyg a {
  color: var(--accent);
  text-decoration: underline;
  cursor: pointer;
}
#wysiwyg .note-tag, #source .note-tag {
  color: var(--accent);
  font-weight: 500;
}
#wysiwyg .todo-item {
  display: flex;
  align-items: flex-start;
  gap: 6px;
  margin: 2px 0 4px 0;
}
#wysiwyg .todo-item input[type="checkbox"] {
  margin: 4px 0 0 0;
  accent-color: var(--accent);
  cursor: pointer;
  flex-shrink: 0;
}
#wysiwyg .todo-item .todo-text {
  flex: 1;
  min-width: 8px;
  outline: none;
}
#wysiwyg .todo-item[data-checked="true"] .todo-text {
  text-decoration: line-through;
  color: var(--muted);
}
#wysiwyg table {
  border-collapse: collapse;
  width: 100%;
  margin: 5px 0 7px 0;
  font-size: 12.5px;
}
#wysiwyg th, #wysiwyg td {
  border: 1px solid var(--border);
  padding: 4px 8px;
  text-align: left;
  min-width: 48px;
}
#wysiwyg th {
  background: var(--result);
  font-weight: 600;
}
#wysiwyg .inline-img-block {
  position: relative;
  display: inline-block;
  margin: 4px 0 6px 0;
  max-width: 100%;
  border-radius: 8px;
  border: 1px solid var(--border);
  background: var(--code-bg);
  overflow: hidden;
  vertical-align: top;
  user-select: none;
}
#wysiwyg .inline-img-block img {
  display: block;
  max-width: 100%;
  max-height: 220px;
  object-fit: contain;
  cursor: pointer;
}
#wysiwyg .inline-img-del {
  position: absolute;
  top: 5px;
  right: 5px;
  width: 20px;
  height: 20px;
  border: none;
  border-radius: 50%;
  background: rgba(20, 18, 16, 0.72);
  color: #fff;
  font-size: 13px;
  line-height: 18px;
  text-align: center;
  cursor: pointer;
  opacity: 0;
  transition: opacity 0.14s ease;
  padding: 0;
}
#wysiwyg .inline-img-block:hover .inline-img-del {
  opacity: 1;
}
body.expanded-mode, body.expanded-mode #wysiwyg, body.expanded-mode #source {
  min-height: 100%;
}

/* ==================== Obsidian 源码风格视图样式 ==================== */
#source .src-line {
  min-height: 1.62em;
  margin: 0;
  padding: 0;
}
#source .src-h1 { font-size: 1.42em; font-weight: 700; line-height: 1.42; margin: 4px 0 4px 0; }
#source .src-h2 { font-size: 1.24em; font-weight: 700; line-height: 1.45; margin: 4px 0 3px 0; }
#source .src-h3 { font-size: 1.12em; font-weight: 600; line-height: 1.5; margin: 3px 0 2px 0; }
#source .src-quote { color: var(--muted); }
#source .src-hr { color: var(--muted); letter-spacing: 1px; }
#source .src-code {
  font-family: Consolas, "Cascadia Mono", monospace;
  font-size: 12.5px;
  background: var(--code-bg);
  padding: 0 6px;
}
#source .src-table {
  font-family: Consolas, "Microsoft YaHei UI", monospace;
  font-size: 12.5px;
  color: var(--ink);
}
#source .md-sym {
  color: var(--muted);
  opacity: 0.72;
  font-weight: 400;
  font-style: normal;
  text-decoration: none;
}
#source strong { font-weight: 700; }
#source em { font-style: italic; }
#source u { text-decoration: underline; }
#source del { text-decoration: line-through; color: var(--muted); }
#source code {
  font-family: Consolas, "Cascadia Mono", monospace;
  font-size: 0.9em;
  background: var(--result);
  padding: 0 4px;
  border-radius: 3px;
}
#source .md-link {
  color: var(--accent);
  text-decoration: underline;
}
</style>
</head>
<body>
<div id="root">
  <div id="wysiwyg" class="editor" contenteditable="true" spellcheck="false" data-empty="true"></div>
  <div id="source" class="editor hidden" contenteditable="true" spellcheck="false" data-empty="true"></div>
</div>
<script>
(function () {
  const wysiwyg = document.getElementById('wysiwyg');
  const source = document.getElementById('source');
  const VALID_HL = new Set(['yellow', 'green', 'blue', 'pink', 'purple']);

  let isSourceMode = false;
  let isComposing = false;
  let suppressNotify = false;
  let tagPopupOpen = false;
  let lastReportedMd = '';
  let lastHeight = 0, documentId = 0, inline = false, maxHeight = 240;
  let lastFormat = '', heightFrame = 0, lastTyping = 0, typingEnd = null;
  // 空光标选色后的待生效高亮色：null = 跟随当前节点，'' = 强制纯文本，'yellow'|... = 下次输入自动包入对应 <mark>
  let pendingHighlightColor = null;

  // 两种视图共享按操作记录的历史。快照只属于当前卡片，不复用浏览器的跨编辑历史。
  let undoStack = [], redoStack = [], current = null;
  let restoring = false;

  function post(msg) {
    if (window.chrome && window.chrome.webview) {
      if (msg.type === 'format') {
        const key = JSON.stringify(msg);
        if (key === lastFormat) return;
        lastFormat = key;
      }
      window.chrome.webview.postMessage({...msg, documentId});
    }
  }

  function activeEditor() { return isSourceMode ? source : wysiwyg; }

  function escHtml(s) {
    return (s || '').replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
  }

  function parseHighlightToken(raw) {
    const m = raw.match(/^\[(yellow|green|blue|pink|purple)\]([\s\S]+)$/i);
    if (m) return { color: m[1].toLowerCase(), inner: m[2] };
    return { color: 'yellow', inner: raw };
  }

  function countWords(md) {
    if (!md) return 0;
    const stripped = md
      .replace(/^!\[[^\]\n]*\]\(assets\/[A-Za-z0-9_\-./]+\)\s*$/gm, '')
      .replace(/```[^\n]*\n?/g, '')
      .replace(/^#{1,3}\s+/gm, '')
      .replace(/^>\s?/gm, '')
      .replace(/^\s*[-*]\s+\[[ xX]\]\s+/gm, '')
      .replace(/^\s*[-*]\s+/gm, '')
      .replace(/^\s*\d+\.\s+/gm, '')
      .replace(/^[-*_]{3,}$/gm, '')
      .replace(/==\[(yellow|green|blue|pink|purple)\]/gi, '')
      .replace(/\*\*|==|~~|<u>|<\/u>|`|\*/g, '')
      .replace(/\[([^\]]+)\]\(https?:\/\/[^\s)]+\)/g, '$1')
      .replace(/\|/g, '');
    return stripped.replace(/\s+/g, '').length;
  }

  // ==================== Markdown -> WYSIWYG HTML ====================
  function renderInlinesHtml(text) {
    if (!text) return '';
    let out = '';
    let i = 0;
    const len = text.length;

    function emitLeaf(seg) {
      if (!seg) return '';
      const re = /(https?:\/\/[^\s<>()"'）)】]+|(?<![A-Za-z0-9_/#])#[\p{L}\p{N}_/\-]+)/gu;
      let res = '';
      let last = 0;
      let m;
      while ((m = re.exec(seg)) !== null) {
        if (m.index > last) res += escHtml(seg.slice(last, m.index));
        const val = m[0];
        if (val.startsWith('http://') || val.startsWith('https://')) {
          res += '<a href="' + escHtml(val) + '">' + escHtml(val) + '</a>';
        } else {
          res += '<span class="note-tag">' + escHtml(val) + '</span>';
        }
        last = m.index + val.length;
      }
      if (last < seg.length) res += escHtml(seg.slice(last));
      return res;
    }

    let plainStart = 0;
    function flushPlain(end) {
      if (end > plainStart) out += emitLeaf(text.slice(plainStart, end));
    }

    while (i < len) {
      if (text[i] === '`') {
        const close = text.indexOf('`', i + 1);
        if (close > i + 1) {
          flushPlain(i);
          out += '<code>' + escHtml(text.slice(i + 1, close)) + '</code>';
          i = close + 1;
          plainStart = i;
          continue;
        }
      }
      if (text[i] === '[') {
        const cb = text.indexOf('](', i + 1);
        if (cb > i + 1) {
          const cp = text.indexOf(')', cb + 2);
          if (cp > cb + 2) {
            const url = text.slice(cb + 2, cp).trim();
            if (/^https?:\/\/\S+$/i.test(url)) {
              flushPlain(i);
              out += '<a href="' + escHtml(url) + '">' + escHtml(text.slice(i + 1, cb)) + '</a>';
              i = cp + 1;
              plainStart = i;
              continue;
            }
          }
        }
      }
      // 组合强调需要先于双星号解析，否则两端会残留可见星号。
      if (text.startsWith('***', i)) {
        const close = text.indexOf('***', i + 3);
        if (close > i + 3) {
          flushPlain(i);
          out += '<strong><em>' + renderInlinesHtml(text.slice(i + 3, close)) + '</em></strong>';
          i = close + 3;
          plainStart = i;
          continue;
        }
      }
      if (text.startsWith('**', i)) {
        const close = text.indexOf('**', i + 2);
        if (close > i + 2) {
          flushPlain(i);
          out += '<strong>' + renderInlinesHtml(text.slice(i + 2, close)) + '</strong>';
          i = close + 2;
          plainStart = i;
          continue;
        }
      }
      if (text[i] === '*' && text[i + 1] !== '*' && i + 2 < len && !/\s/.test(text[i + 1])) {
        let close = -1;
        for (let j = i + 1; j < len; j++) {
          if (text[j] !== '*') continue;
          if (text[j + 1] === '*') { j++; continue; }
          if (!/\s/.test(text[j - 1])) { close = j; break; }
        }
        if (close > i + 1) {
          flushPlain(i);
          out += '<em>' + renderInlinesHtml(text.slice(i + 1, close)) + '</em>';
          i = close + 1;
          plainStart = i;
          continue;
        }
      }
      if (text.startsWith('==', i)) {
        const close = text.indexOf('==', i + 2);
        if (close > i + 2) {
          flushPlain(i);
          const hl = parseHighlightToken(text.slice(i + 2, close));
          out += '<mark data-hl="' + hl.color + '">' + renderInlinesHtml(hl.inner) + '</mark>';
          i = close + 2;
          plainStart = i;
          continue;
        }
      }
      if (text.startsWith('<u>', i)) {
        const close = text.indexOf('</u>', i + 3);
        if (close > i + 3) {
          flushPlain(i);
          out += '<u>' + renderInlinesHtml(text.slice(i + 3, close)) + '</u>';
          i = close + 4;
          plainStart = i;
          continue;
        }
      }
      if (text.startsWith('~~', i)) {
        const close = text.indexOf('~~', i + 2);
        if (close > i + 2) {
          flushPlain(i);
          out += '<del>' + renderInlinesHtml(text.slice(i + 2, close)) + '</del>';
          i = close + 2;
          plainStart = i;
          continue;
        }
      }
      i++;
    }
    flushPlain(len);
    return out;
  }

  function splitTableRow(line) {
    let t = line.trim();
    if (!t.includes('|')) return null;
    if (t.startsWith('|')) t = t.slice(1);
    if (t.endsWith('|')) t = t.slice(0, -1);
    const parts = t.split('|').map(c => c.trim());
    return parts.length >= 2 ? parts : null;
  }

  function isTableSep(line) {
    const cells = splitTableRow(line);
    if (!cells) return false;
    return cells.every(c => /^:?-{3,}:?$/.test(c));
  }

  function markdownToWysiwygHtml(md) {
    if (!md) return '<p><br></p>';
    const lines = md.replace(/\r\n/g, '\n').replace(/\r/g, '\n').split('\n');
    const html = [];
    let i = 0;

    while (i < lines.length) {
      const line = lines[i];
      const trimmed = line.trim();

      if (trimmed.startsWith('```')) {
        const lang = trimmed.slice(3).trim();
        const buf = [];
        i++;
        while (i < lines.length && !lines[i].trim().startsWith('```')) {
          buf.push(lines[i]);
          i++;
        }
        if (i < lines.length) i++;
        const rawCode = buf.join('\n');
        // 空代码块保留零宽字符占位（序列化时自动剥离），确保 Chromium 返回真实光标坐标，杜绝输入法跳左上角 (0,0)。
        html.push('<pre class="code-block" data-lang="' + escHtml(lang) + '"><code>' + (rawCode ? escHtml(rawCode) : '\u200B') + '</code></pre>');
        continue;
      }

      if (/^(---|___|\*\*\*)$/.test(trimmed)) {
        html.push('<hr>');
        i++;
        continue;
      }

      const imgM = trimmed.match(/^!\[([^\]]*)\]\((assets\/[A-Za-z0-9_\-./]+)\)$/);
      if (imgM && !imgM[2].includes('..')) {
        html.push(buildInlineImageHtml(imgM[2], imgM[1]));
        i++;
        continue;
      }

      const headerCells = splitTableRow(line);
      if (headerCells && i + 1 < lines.length && isTableSep(lines[i + 1])) {
        const rows = [headerCells];
        i += 2;
        while (i < lines.length && lines[i].trim() !== '') {
          const r = splitTableRow(lines[i]);
          if (!r) break;
          rows.push(r);
          i++;
        }
        const cols = Math.max(...rows.map(r => r.length));
        let tbl = '<table><thead><tr>';
        for (let c = 0; c < cols; c++) tbl += '<th>' + renderInlinesHtml(rows[0][c] || '') + '</th>';
        tbl += '</tr></thead><tbody>';
        for (let r = 1; r < rows.length; r++) {
          tbl += '<tr>';
          for (let c = 0; c < cols; c++) tbl += '<td>' + renderInlinesHtml(rows[r][c] || '') + '</td>';
          tbl += '</tr>';
        }
        tbl += '</tbody></table>';
        html.push(tbl);
        continue;
      }

      const todoM = line.match(/^\s*[-*]\s+\[([ xX])\]\s?(.*)$/);
      if (todoM) {
        const checked = todoM[1] !== ' ';
        html.push('<div class="todo-item" data-checked="' + checked + '"><input type="checkbox" contenteditable="false"' + (checked ? ' checked' : '') + '><span class="todo-text">' + (renderInlinesHtml(todoM[2]) || '<br>') + '</span></div>');
        i++;
        continue;
      }

      if (/^[-*]\s+/.test(line)) {
        const items = [];
        while (i < lines.length && /^[-*]\s+/.test(lines[i]) && !/^\s*[-*]\s+\[[ xX]\]/.test(lines[i])) {
          items.push('<li>' + (renderInlinesHtml(lines[i].replace(/^[-*]\s+/, '')) || '<br>') + '</li>');
          i++;
        }
        html.push('<ul>' + items.join('') + '</ul>');
        continue;
      }

      if (/^\d+\.\s+/.test(line)) {
        const items = [];
        while (i < lines.length && /^\d+\.\s+/.test(lines[i])) {
          items.push('<li>' + (renderInlinesHtml(lines[i].replace(/^\d+\.\s+/, '')) || '<br>') + '</li>');
          i++;
        }
        html.push('<ol>' + items.join('') + '</ol>');
        continue;
      }

      if (line.startsWith('### ')) { html.push('<h3>' + (renderInlinesHtml(line.slice(4)) || '<br>') + '</h3>'); i++; continue; }
      if (line.startsWith('## ')) { html.push('<h2>' + (renderInlinesHtml(line.slice(3)) || '<br>') + '</h2>'); i++; continue; }
      if (line.startsWith('# ')) { html.push('<h1>' + (renderInlinesHtml(line.slice(2)) || '<br>') + '</h1>'); i++; continue; }

      if (line.startsWith('> ') || trimmed === '>') {
        html.push('<blockquote>' + (renderInlinesHtml(line.length > 2 ? line.slice(2) : '') || '<br>') + '</blockquote>');
        i++;
        continue;
      }

      html.push('<p>' + (renderInlinesHtml(line) || '<br>') + '</p>');
      i++;
    }

    return html.length ? html.join('') : '<p><br></p>';
  }

  // ==================== WYSIWYG HTML -> Markdown ====================
  function serializeInlineNode(node, inHighlight = false) {
    if (node.nodeType === Node.TEXT_NODE) return node.nodeValue.replace(/\u200B/g, '');
    if (node.nodeType !== Node.ELEMENT_NODE) return '';
    const tag = node.tagName;
    if (tag === 'BR') return '\n';
    if (tag === 'INPUT') return '';

    const isMark = tag === 'MARK';
    const nextInHl = inHighlight || isMark;

    let inner = '';
    const children = Array.from(node.childNodes);
    for (let idx = 0; idx < children.length; idx++) {
      const c = children[idx];
      // 忽略块/行内末尾用于撑开空行的占位 <br>
      if (c.nodeType === Node.ELEMENT_NODE && c.tagName === 'BR' && idx === children.length - 1) continue;
      inner += serializeInlineNode(c, nextInHl);
    }
    if (!inner) return '';

    if (tag === 'CODE') return '`' + inner + '`';
    if (tag === 'A') {
      const href = node.getAttribute('href') || '';
      if (href && href !== inner) return '[' + inner + '](' + href + ')';
      return inner;
    }

    const style = node.style || {};
    const bold = tag === 'B' || tag === 'STRONG' || style.fontWeight === 'bold' || parseInt(style.fontWeight, 10) >= 600;
    const italic = tag === 'I' || tag === 'EM' || style.fontStyle === 'italic';
    const under = tag === 'U' || (style.textDecoration || '').includes('underline') || (style.textDecorationLine || '').includes('underline');
    const strike = tag === 'S' || tag === 'STRIKE' || tag === 'DEL' || (style.textDecoration || '').includes('line-through') || (style.textDecorationLine || '').includes('line-through');
    // 防止嵌套 <mark> 输出 ==== 导致整行高亮配对错位
    const hlColor = (isMark && !inHighlight) ? (node.getAttribute('data-hl') || 'yellow') : '';

    let res = inner;
    if (hlColor) {
      res = hlColor === 'yellow' ? '==' + res + '==' : '==[' + hlColor + ']' + res + '==';
    }
    if (under) res = '<u>' + res + '</u>';
    if (strike) res = '~~' + res + '~~';
    if (italic) res = '*' + res + '*';
    if (bold) res = '**' + res + '**';
    return res;
  }

  function serializeChildrenInlines(el) {
    // 合并相邻同色 <mark>，避免产生无意义的 ==a====b==
    let s = '';
    const children = Array.from(el.childNodes);
    for (let idx = 0; idx < children.length; idx++) {
      const c = children[idx];
      if (c.nodeType === Node.ELEMENT_NODE && c.tagName === 'BR' && idx === children.length - 1) continue;
      const part = serializeInlineNode(c, false);
      if (!part) continue;
      // 相邻高亮由各自的结束和起始标记分隔，不插入用户没输入的空格。
      s += part;
    }
    return s;
  }

  function wysiwygToMarkdown() {
    const lines = [];
    for (const node of wysiwyg.childNodes) {
      if (node.nodeType === Node.TEXT_NODE) {
        const t = node.nodeValue.replace(/\u200B/g, '');
        if (t) lines.push(t);
        continue;
      }
      if (node.nodeType !== Node.ELEMENT_NODE) continue;
      const tag = node.tagName;

      // 普通长文以纯文本段落为主，跳过逐个子节点分配数组及行内样式解析。
      if (tag === 'P' && !node.firstElementChild) {
        lines.push(node.textContent.replace(/\u200B/g, ''));
        continue;
      }
      if (tag === 'H1') { lines.push('# ' + serializeChildrenInlines(node)); continue; }
      if (tag === 'H2') { lines.push('## ' + serializeChildrenInlines(node)); continue; }
      if (tag === 'H3') { lines.push('### ' + serializeChildrenInlines(node)); continue; }
      if (tag === 'BLOCKQUOTE') { lines.push('> ' + serializeChildrenInlines(node)); continue; }
      if (tag === 'HR') { lines.push('---'); continue; }
      if (node.classList && node.classList.contains('inline-img-block')) {
        const src = node.getAttribute('data-src') || '';
        const alt = node.getAttribute('data-alt') || '';
        if (src) lines.push('![' + alt + '](' + src + ')');
        continue;
      }
      if (tag === 'PRE') {
        const lang = node.getAttribute('data-lang') || '';
        const code = extractLineText(bodyOf(node));
        // 丢弃完全空白且无语言标记的空代码块壳子，防止历史残留扁平空框反复保存。
        if (!code.trim() && !lang) continue;
        lines.push('```' + lang);
        lines.push(code);
        lines.push('```');
        continue;
      }
      if (tag === 'UL') {
        for (const li of node.children) {
          if (li.tagName === 'LI') lines.push('- ' + serializeChildrenInlines(li));
        }
        continue;
      }
      if (tag === 'OL') {
        let idx = 1;
        for (const li of node.children) {
          if (li.tagName === 'LI') lines.push((idx++) + '. ' + serializeChildrenInlines(li));
        }
        continue;
      }
      if (tag === 'TABLE') {
        const trs = Array.from(node.querySelectorAll('tr'));
        if (trs.length > 0) {
          const toRow = tr => '| ' + Array.from(tr.children).map(td => serializeChildrenInlines(td).replace(/\|/g, '\\|')).join(' | ') + ' |';
          const colCount = trs[0].children.length || 1;
          lines.push(toRow(trs[0]));
          lines.push('| ' + Array(colCount).fill('---').join(' | ') + ' |');
          for (let r = 1; r < trs.length; r++) lines.push(toRow(trs[r]));
        }
        continue;
      }
      if (node.classList && node.classList.contains('todo-item')) {
        const cb = node.querySelector('input[type="checkbox"]');
        const mark = (cb && cb.checked) ? 'x' : ' ';
        // 原生全选覆盖或退格可能把文字留在复选框旁。始终序列化整行，INPUT 本身不输出。
        lines.push((cb ? '- [' + mark + '] ' : '') + serializeChildrenInlines(node));
        continue;
      }
      lines.push(serializeChildrenInlines(node));
    }


    return lines.join('\n');
  }

  // ==================== WYSIWYG 多色高亮：精准包裹、切色与彻底清除 ====================
  function findAncestorMark(node) {
    let cur = node;
    while (cur && cur !== wysiwyg) {
      if (cur.nodeType === Node.ELEMENT_NODE && cur.tagName === 'MARK') return cur;
      cur = cur.parentNode;
    }
    return null;
  }

  function unwrapElement(el) {
    const parent = el.parentNode;
    if (!parent) return;
    while (el.firstChild) parent.insertBefore(el.firstChild, el);
    parent.removeChild(el);
  }

  function applyHighlightInWysiwyg(colorKey) {
    wysiwyg.focus();
    const sel = window.getSelection();
    if (!sel || sel.rangeCount === 0) return;
    const range = sel.getRangeAt(0);
    const validColor = VALID_HL.has(colorKey) ? colorKey : '';

    if (range.collapsed) {
      const existingMark = findAncestorMark(range.startContainer);
      // 清除高亮，或对同一颜色再次点击即取消
      if (!validColor || (existingMark && (existingMark.getAttribute('data-hl') || 'yellow') === validColor)) {
        pendingHighlightColor = '';
        if (existingMark) {
          const afterRange = document.createRange();
          afterRange.setStart(range.startContainer, range.startOffset);
          afterRange.setEnd(existingMark, existingMark.childNodes.length);
          const trailingFrag = afterRange.extractContents();

          const exitText = document.createTextNode('\u200B');
          existingMark.after(exitText);

          if ((trailingFrag.textContent || '').replace(/\u200B/g, '').length > 0) {
            const trailingMark = document.createElement('mark');
            trailingMark.setAttribute('data-hl', existingMark.getAttribute('data-hl') || 'yellow');
            trailingMark.appendChild(trailingFrag);
            exitText.after(trailingMark);
          }
          if ((existingMark.textContent || '').replace(/\u200B/g, '').length === 0) {
            existingMark.remove();
          }

          const newRange = document.createRange();
          newRange.setStart(exitText, 1);
          newRange.collapse(true);
          sel.removeAllRanges();
          sel.addRange(newRange);
        }
        return;
      }

      // 空光标开启或切换高亮色：若正在旧色 <mark> 内则先跳出，设置 pendingHighlightColor 由下次真实输入（中英文）自动包裹
      if (existingMark) {
        const afterRange = document.createRange();
        afterRange.setStart(range.startContainer, range.startOffset);
        afterRange.setEnd(existingMark, existingMark.childNodes.length);
        const trailingFrag = afterRange.extractContents();
        const exitText = document.createTextNode('\u200B');
        existingMark.after(exitText);
        if ((trailingFrag.textContent || '').replace(/\u200B/g, '').length > 0) {
          const trailingMark = document.createElement('mark');
          trailingMark.setAttribute('data-hl', existingMark.getAttribute('data-hl') || 'yellow');
          trailingMark.appendChild(trailingFrag);
          exitText.after(trailingMark);
        }
        if ((existingMark.textContent || '').replace(/\u200B/g, '').length === 0) existingMark.remove();
        const nr = document.createRange();
        nr.setStart(exitText, 1);
        nr.collapse(true);
        sel.removeAllRanges();
        sel.addRange(nr);
      }
      pendingHighlightColor = validColor;
      return;
    }

    pendingHighlightColor = null;

    // 不能把跨段落的选区整个塞进 mark。每行分别截取前、中、后三段，
    // 保留原来的加粗等外层样式，待办框和列表容器不参与行内标色。
    const points = selectionAt();
    if (!points) return;
    const [a,b] = points, rows = rowsOf(wysiwyg);
    const startMark = findAncestorMark(range.startContainer);
    const clear = !validColor || (startMark && startMark === findAncestorMark(range.endContainer)
      && (startMark.dataset.hl || 'yellow') === validColor);
    const changes = [];
    for (let i=a.line; i<=b.line; i++) {
      if (rows[i].matches('table,pre,hr')) continue;
      const row = bodyOf(rows[i]);
      const start = i === a.line ? a.offset : 0;
      const end = i === b.line ? b.offset : row.textContent.length;
      if (start >= end) continue;
      function slice(lo, hi) {
        const copy = row.cloneNode(true);
        const r = document.createRange();
        r.selectNodeContents(copy);
        r.setStart(...textPoint(copy, hi));
        r.deleteContents();
        r.selectNodeContents(copy);
        r.setEnd(...textPoint(copy, lo));
        r.deleteContents();
        return copy;
      }
      const before = slice(0,start), middle = slice(start,end), after = slice(end,row.textContent.length);
      middle.querySelectorAll('mark').forEach(unwrapElement);
      const fragment = document.createDocumentFragment();
      fragment.append(...before.childNodes);
      if (clear) fragment.append(...middle.childNodes);
      else {
        const mark = document.createElement('mark');
        mark.dataset.hl = validColor;
        mark.append(...middle.childNodes);
        fragment.append(mark);
      }
      fragment.append(...after.childNodes);
      changes.push([row, fragment]);
    }
    for (const [row, fragment] of changes) row.replaceChildren(fragment);
    restoreSelection(points);
  }

  function applyPendingHighlightToInsertedText(insertedText) {
    if (!pendingHighlightColor || !insertedText || isSourceMode) return false;
    const sel = window.getSelection();
    if (!sel || !sel.isCollapsed || sel.rangeCount === 0) return false;
    let node = sel.anchorNode;
    let endOff = sel.anchorOffset;
    // Chromium 在空 <p><br></p> 插入文本后，anchorNode 常指向 <p> 元素节点而非新创建的 TextNode
    if (node && node.nodeType === Node.ELEMENT_NODE && endOff > 0) {
      const prev = node.childNodes[endOff - 1];
      if (prev && prev.nodeType === Node.TEXT_NODE) {
        node = prev;
        endOff = prev.nodeValue.length;
      }
    }
    if (!node || node.nodeType !== Node.TEXT_NODE) return false;
    if (findAncestorMark(node)) {
      pendingHighlightColor = null;
      return false;
    }
    const startOff = Math.max(0, endOff - insertedText.length);
    const actual = node.nodeValue.slice(startOff, endOff);
    if (!actual) return false;

    const prefix = node.nodeValue.slice(0, startOff);
    const suffix = node.nodeValue.slice(endOff);
    const parent = node.parentNode;

    const mark = document.createElement('mark');
    mark.setAttribute('data-hl', pendingHighlightColor);
    const txt = document.createTextNode(actual);
    mark.appendChild(txt);

    if (prefix) parent.insertBefore(document.createTextNode(prefix), node);
    parent.insertBefore(mark, node);
    if (suffix) parent.insertBefore(document.createTextNode(suffix), node);
    parent.removeChild(node);

    // 将光标留在已包含真实文字的 <mark> 内部末尾，后续中英文打字自然延续高亮
    const nr = document.createRange();
    nr.setStart(txt, txt.nodeValue.length);
    nr.collapse(true);
    sel.removeAllRanges();
    sel.addRange(nr);
    pendingHighlightColor = null;
    return true;
  }

  // ==================== Obsidian 源码视图渲染与撤回栈 ====================
  function highlightSourceInline(text) {
    if (!text) return '';
    let out = '';
    let i = 0;
    const len = text.length;
    let plainStart = 0;

    function emitLeaf(seg) {
      if (!seg) return '';
      const re = /(https?:\/\/[^\s<>()"'）)】]+|(?<![A-Za-z0-9_/#])#[\p{L}\p{N}_/\-]+)/gu;
      let res = '';
      let last = 0;
      let m;
      while ((m = re.exec(seg)) !== null) {
        if (m.index > last) res += escHtml(seg.slice(last, m.index));
        const val = m[0];
        if (val.startsWith('http://') || val.startsWith('https://')) {
          res += '<span class="md-link">' + escHtml(val) + '</span>';
        } else {
          res += '<span class="note-tag">' + escHtml(val) + '</span>';
        }
        last = m.index + val.length;
      }
      if (last < seg.length) res += escHtml(seg.slice(last));
      return res;
    }

    function flushPlain(end) {
      if (end > plainStart) out += emitLeaf(text.slice(plainStart, end));
    }

    while (i < len) {
      if (text[i] === '`') {
        const close = text.indexOf('`', i + 1);
        if (close > i + 1) {
          flushPlain(i);
          out += '<span class="md-sym">`</span><code>' + escHtml(text.slice(i + 1, close)) + '</code><span class="md-sym">`</span>';
          i = close + 1;
          plainStart = i;
          continue;
        }
      }
      if (text[i] === '[') {
        const cb = text.indexOf('](', i + 1);
        if (cb > i + 1) {
          const cp = text.indexOf(')', cb + 2);
          if (cp > cb + 2) {
            const url = text.slice(cb + 2, cp).trim();
            if (/^https?:\/\/\S+$/i.test(url)) {
              flushPlain(i);
              out += '<span class="md-sym">[</span><span class="md-link">' + escHtml(text.slice(i + 1, cb)) + '</span><span class="md-sym">](' + escHtml(url) + ')</span>';
              i = cp + 1;
              plainStart = i;
              continue;
            }
          }
        }
      }
      // 组合强调需要先于双星号解析，否则两端会残留可见星号。
      if (text.startsWith('***', i)) {
        const close = text.indexOf('***', i + 3);
        if (close > i + 3) {
          flushPlain(i);
          out += '<span class="md-sym">***</span><strong><em>' + highlightSourceInline(text.slice(i + 3, close)) + '</em></strong><span class="md-sym">***</span>';
          i = close + 3;
          plainStart = i;
          continue;
        }
      }
      if (text.startsWith('**', i)) {
        const close = text.indexOf('**', i + 2);
        if (close > i + 2) {
          flushPlain(i);
          out += '<span class="md-sym">**</span><strong>' + highlightSourceInline(text.slice(i + 2, close)) + '</strong><span class="md-sym">**</span>';
          i = close + 2;
          plainStart = i;
          continue;
        }
      }
      if (text[i] === '*' && text[i + 1] !== '*' && i + 2 < len && !/\s/.test(text[i + 1])) {
        let close = -1;
        for (let j = i + 1; j < len; j++) {
          if (text[j] !== '*') continue;
          if (text[j + 1] === '*') { j++; continue; }
          if (!/\s/.test(text[j - 1])) { close = j; break; }
        }
        if (close > i + 1) {
          flushPlain(i);
          out += '<span class="md-sym">*</span><em>' + highlightSourceInline(text.slice(i + 1, close)) + '</em><span class="md-sym">*</span>';
          i = close + 1;
          plainStart = i;
          continue;
        }
      }
      if (text.startsWith('==', i)) {
        const close = text.indexOf('==', i + 2);
        if (close > i + 2) {
          flushPlain(i);
          const raw = text.slice(i + 2, close);
          const hl = parseHighlightToken(raw);
          const openSym = hl.color === 'yellow' && !raw.startsWith('[yellow]') ? '==' : '==[' + hl.color + ']';
          out += '<span class="md-sym">' + escHtml(openSym) + '</span><mark data-hl="' + hl.color + '">' + highlightSourceInline(hl.inner) + '</mark><span class="md-sym">==</span>';
          i = close + 2;
          plainStart = i;
          continue;
        }
      }
      if (text.startsWith('<u>', i)) {
        const close = text.indexOf('</u>', i + 3);
        if (close > i + 3) {
          flushPlain(i);
          out += '<span class="md-sym">&lt;u&gt;</span><u>' + highlightSourceInline(text.slice(i + 3, close)) + '</u><span class="md-sym">&lt;/u&gt;</span>';
          i = close + 4;
          plainStart = i;
          continue;
        }
      }
      if (text.startsWith('~~', i)) {
        const close = text.indexOf('~~', i + 2);
        if (close > i + 2) {
          flushPlain(i);
          out += '<span class="md-sym">~~</span><del>' + highlightSourceInline(text.slice(i + 2, close)) + '</del><span class="md-sym">~~</span>';
          i = close + 2;
          plainStart = i;
          continue;
        }
      }
      i++;
    }
    flushPlain(len);
    return out;
  }

  function renderSourceLineElement(div, line, inCode) {
    div.className = 'src-line';
    if (!line) {
      div.innerHTML = '<br>';
      return;
    }
    const trimmed = line.trim();
    if (trimmed.startsWith('```')) {
      div.classList.add('src-code');
      div.innerHTML = '<span class="md-sym">' + escHtml(line) + '</span>';
      return;
    }
    if (inCode) {
      div.classList.add('src-code');
      div.innerHTML = escHtml(line);
      return;
    }
    if (/^(---|___|\*\*\*)$/.test(trimmed)) {
      div.classList.add('src-hr');
      div.innerHTML = '<span class="md-sym">' + escHtml(line) + '</span>';
      return;
    }
    const srcImgM = trimmed.match(/^(!\[[^\]]*\]\()(assets\/[A-Za-z0-9_\-./]+)(\))$/);
    if (srcImgM) {
      div.innerHTML = '<span class="md-sym">' + escHtml(srcImgM[1]) + '</span><span class="md-link">' + escHtml(srcImgM[2]) + '</span><span class="md-sym">' + escHtml(srcImgM[3]) + '</span>';
      return;
    }
    if (line.startsWith('### ')) {
      div.classList.add('src-h3');
      div.innerHTML = '<span class="md-sym">### </span>' + highlightSourceInline(line.slice(4));
      return;
    }
    if (line.startsWith('## ')) {
      div.classList.add('src-h2');
      div.innerHTML = '<span class="md-sym">## </span>' + highlightSourceInline(line.slice(3));
      return;
    }
    if (line.startsWith('# ')) {
      div.classList.add('src-h1');
      div.innerHTML = '<span class="md-sym"># </span>' + highlightSourceInline(line.slice(2));
      return;
    }
    if (line.startsWith('> ') || trimmed === '>') {
      div.classList.add('src-quote');
      const prefix = line.startsWith('> ') ? '&gt; ' : '&gt;';
      div.innerHTML = '<span class="md-sym">' + prefix + '</span>' + highlightSourceInline(line.length > 2 ? line.slice(2) : '');
      return;
    }
    const todoM = line.match(/^(\s*[-*]\s+\[[ xX]\]\s?)(.*)$/);
    if (todoM) {
      div.innerHTML = '<span class="md-sym">' + escHtml(todoM[1]) + '</span>' + highlightSourceInline(todoM[2]);
      return;
    }
    const ulM = line.match(/^(\s*[-*]\s+)(.*)$/);
    if (ulM) {
      div.innerHTML = '<span class="md-sym">' + escHtml(ulM[1]) + '</span>' + highlightSourceInline(ulM[2]);
      return;
    }
    const olM = line.match(/^(\s*\d+\.\s+)(.*)$/);
    if (olM) {
      div.innerHTML = '<span class="md-sym">' + escHtml(olM[1]) + '</span>' + highlightSourceInline(olM[2]);
      return;
    }
    if (splitTableRow(line)) {
      div.classList.add('src-table');
      const parts = line.split('|');
      div.innerHTML = parts.map(p => highlightSourceInline(p)).join('<span class="md-sym">|</span>');
      return;
    }
    div.innerHTML = highlightSourceInline(line);
  }

  function renderSourceFromMarkdown(md) {
    const lines = (md || '').replace(/\r\n/g, '\n').replace(/\r/g, '\n').split('\n');
    source.innerHTML = '';
    let inCode = false;
    for (const line of lines) {
      const isFence = line.trim().startsWith('```');
      const div = document.createElement('div');
      renderSourceLineElement(div, line, inCode);
      if (isFence) inCode = !inCode;
      source.appendChild(div);
    }
    if (source.children.length === 0) {
      const div = document.createElement('div');
      div.className = 'src-line';
      div.innerHTML = '<br>';
      source.appendChild(div);
    }
  }

  function extractLineText(el) {
    let out = '';
    const children = Array.from(el.childNodes);
    for (let i = 0; i < children.length; i++) {
      const c = children[i];
      if (c.nodeType === Node.TEXT_NODE) {
        out += c.nodeValue.replace(/\u200B/g, '');
      } else if (c.nodeType === Node.ELEMENT_NODE) {
        if (c.tagName === 'BR') {
          if (i < children.length - 1) out += '\n';
        } else {
          out += extractLineText(c);
        }
      }
    }
    return out;
  }

  function sourceToMarkdown() {
    const lines = [];
    for (const child of source.childNodes) {
      if (child.nodeType === Node.TEXT_NODE) {
        lines.push(...child.nodeValue.replace(/\u200B/g, '').split('\n'));
      } else if (child.nodeType === Node.ELEMENT_NODE) {
        lines.push(...extractLineText(child).split('\n'));
      }
    }
    return lines.join('\n');
  }

  function getSourceCaretPosition() {
    const sel = window.getSelection();
    if (!sel || sel.rangeCount === 0) return { line: 0, offset: 0 };
    const range = sel.getRangeAt(0);
    let lineEl = range.startContainer;
    while (lineEl && lineEl.parentNode !== source) lineEl = lineEl.parentNode;
    const children = Array.from(source.children);
    const lineIdx = lineEl ? Math.max(0, children.indexOf(lineEl)) : 0;
    if (!lineEl) return { line: lineIdx, offset: 0 };
    const pre = document.createRange();
    pre.selectNodeContents(lineEl);
    pre.setEnd(range.startContainer, range.startOffset);
    return { line: lineIdx, offset: pre.toString().length };
  }

  function setSourceCaretPosition(lineIdx, offset) {
    const children = Array.from(source.children);
    if (children.length === 0) return;
    const target = children[Math.max(0, Math.min(lineIdx, children.length - 1))];
    const sel = window.getSelection();
    const range = document.createRange();
    let remaining = Math.max(0, offset);
    const walker = document.createTreeWalker(target, NodeFilter.SHOW_TEXT);
    let node;
    let placed = false;
    while ((node = walker.nextNode())) {
      const len = node.nodeValue.length;
      if (remaining <= len) {
        range.setStart(node, remaining);
        range.collapse(true);
        placed = true;
        break;
      }
      remaining -= len;
    }
    if (!placed) {
      range.selectNodeContents(target);
      range.collapse(false);
    }
    sel.removeAllRanges();
    sel.addRange(range);
  }

  // 统一使用逻辑行和文字偏移。列表容器末尾是最后一项末尾，不能把整张列表当作一行。
  function rowsOf(ed) {
    return Array.from(ed.children).flatMap(el => el.matches('ul,ol') ? Array.from(el.children) : [el]);
  }

  function bodyOf(row) {
    if (row.matches('.todo-item')) return row.querySelector(':scope > .todo-text') || row;
    if (row.matches('pre')) return row.querySelector(':scope > code') || row;
    return row;
  }

  function selectionAt(ed = activeEditor()) {
    const sel = getSelection();
    if (!sel.rangeCount || !ed.contains(sel.anchorNode) || !ed.contains(sel.focusNode)) return null;
    // 单点输入只需累计光标前的行数，避免每次按键构造全文行数组和两个 Range。
    const anchor = sel.anchorNode;
    if (sel.isCollapsed && anchor.nodeType === Node.TEXT_NODE && anchor.parentNode.parentNode === ed &&
        anchor.parentNode.firstChild === anchor && !anchor.parentNode.matches('ul,ol')) {
      let line = 0;
      for (let row = anchor.parentNode.previousElementSibling; row; row = row.previousElementSibling)
        line += row.tagName === 'UL' || row.tagName === 'OL' ? row.childElementCount : 1;
      return [{line, offset:sel.anchorOffset}, {line, offset:sel.anchorOffset}];
    }
    const rows = rowsOf(ed);
    if (!rows.length) return null;
    function point(node, offset) {
      if (node === ed || node.nodeName === 'UL' || node.nodeName === 'OL') {
        // 折叠光标位于两段之间时归属后一段；跨段选区的结束点仍按前一段末尾计算。
        if (sel.isCollapsed && offset < node.childNodes.length) {
          const next = node.childNodes[offset];
          const row = next.matches?.('ul,ol') ? next.firstElementChild : next;
          if (rows.includes(row)) return {line:rows.indexOf(row), offset:0};
        }
        const child = node.childNodes[Math.max(0, offset - 1)];
        const row = child?.matches?.('ul,ol') ? (offset ? child.lastElementChild : child.firstElementChild) : child;
        return { line: Math.max(0, rows.indexOf(row)), offset: offset ? (row?.textContent.length || 0) : 0 };
      }
      const line = rows.findIndex(row => row.contains(node));
      if (line < 0) return { line: 0, offset: 0 };
      const r = document.createRange();
      r.selectNodeContents(rows[line]);
      r.setEnd(node, offset);
      return { line, offset: r.toString().length };
    }
    const range = sel.getRangeAt(0);
    const start = point(range.startContainer, range.startOffset);
    return [start, range.collapsed ? {...start} : point(range.endContainer, range.endOffset)];
  }

  function textPoint(row, offset) {
    const walker = document.createTreeWalker(row, NodeFilter.SHOW_TEXT);
    let text;
    while ((text = walker.nextNode())) {
      if (offset <= text.length) return [text, Math.max(0, offset)];
      offset -= text.length;
    }
    return [row, row.lastChild?.nodeName === 'BR' ? row.childNodes.length - 1 : row.childNodes.length];
  }

  function restoreSelection(points) {
    const rows = rowsOf(activeEditor());
    if (!rows.length || !points) return;
    const locate = ({line, offset}) => textPoint(bodyOf(rows[Math.min(line, rows.length - 1)]), offset);
    getSelection().setBaseAndExtent(...locate(points[0]), ...locate(points[1]));
  }

  function caret(line, offset) {
    const point = {line, offset};
    restoreSelection([point, point]);
  }

  // 源码行包含 Markdown 前缀和行内定界符。只换视图时保留原来的文字位置。
  function mapSelection(points, md, toSource) {
    if (!points) return null;
    const lines = md.split('\n'), rows = rowsOf(wysiwyg);
    const starts = [];
    let next = 0;
    for (const row of rows) {
      const code = row.tagName === 'PRE';
      starts.push(next + (code ? 1 : 0));
      next += row.tagName === 'TABLE' ? row.rows.length + 1 : row.textContent.split('\n').length + (code ? 2 : 0);
    }
    return points.map(({line, offset}) => {
      const index = toSource ? line : Math.max(0, starts.findLastIndex(n => n <= line));
      const row = rows[index];
      if (!row) return {line, offset};
      // 高亮切色产生的零宽占位不会进入 Markdown，映射时扣除它们。
      if (toSource) offset = row.textContent.slice(0, offset).replace(/\u200B/g, '').length;
      const text = row.textContent.replace(/\u200B/g, '');
      const part = toSource ? text.slice(0, offset).split('\n').length - 1 : Math.max(0, line - starts[index]);
      const parts = text.split('\n'), visible = parts[part] || '';
      const prior = parts.slice(0, part).reduce((n, s) => n + s.length + 1, 0);
      const raw = lines[starts[index] + part] || '';
      const prefix = row.matches('li,.todo-item,h1,h2,h3,blockquote') ? (raw.match(/^(?:[-*] \[[ xX]\] |[-*] |\d+\. |#{1,3} |> )/)?.[0].length || 0) : 0;
      let pos = prefix, count = 0;
      while (count < visible.length && (!toSource || count < offset - prior)) {
        const hit = raw.indexOf(visible[count], pos);
        if (hit < 0 || (!toSource && hit >= offset)) break;
        pos = hit + 1;
        count++;
      }
      return toSource ? {line: starts[index] + part, offset: pos} : {line: index, offset: prior + count};
    });
  }

  function snapshot(md) {
    return {md, source: isSourceMode, points: selectionAt(), html: isSourceMode ? null : wysiwyg.innerHTML};
  }

  function rememberSelection() {
    if (current && !isComposing && !restoring) current.points = selectionAt() || current.points;
  }

  function recordEdit(md, typing) {
    if (restoring || isComposing) return;
    if (current && current.md !== md) {
      // 连续同段输入合并为一次撤销，移动光标、切换格式或换行均重新分组。
      const now = performance.now(), [start,end] = current.points || [];
      const merge = typing && now - lastTyping < 600 && typingEnd && start && end &&
        start.line === end.line && start.offset === end.offset &&
        start.line === typingEnd.line && start.offset === typingEnd.offset;
      if (!merge) undoStack.push(current);
      lastTyping = typing ? now : 0;
      // 长笔记同时限制数量与累计字符数，至少允许撤销最近一次编辑。
      let size = 0;
      for (let i = undoStack.length - 1; i >= 0; i--) {
        size += undoStack[i].md.length + (undoStack[i].html?.length || 0);
        if (i < undoStack.length - 1 && (size > 4000000 || undoStack.length - i > 100)) {
          undoStack.splice(0, i + 1);
          break;
        }
      }
      redoStack = [];
    }
    current = snapshot(md);
    typingEnd = typing ? current.points?.[1] : null;
  }

  function stepHistory(redo) {
    typingEnd = null;
    const from = redo ? redoStack : undoStack;
    if (!from.length || !current) return;
    const target = from.pop();
    (redo ? undoStack : redoStack).push(current);
    restoring = true;
    try {
      closeTagPopup();
      pendingHighlightColor = null;
      if (isSourceMode) renderSourceFromMarkdown(target.md);
      else wysiwyg.innerHTML = target.html ?? markdownToWysiwygHtml(target.md);
      activeEditor().focus();
      restoreSelection(target.source === isSourceMode ? target.points : mapSelection(target.points, target.md, isSourceMode));
      current = snapshot(getMarkdown());
      notifyChange();
    } finally { restoring = false; }
  }

  function refreshSourceHighlightPreservingCaret() {
    const pos = getSourceCaretPosition();
    const md = sourceToMarkdown();
    renderSourceFromMarkdown(md);
    setSourceCaretPosition(pos.line, pos.offset);
  }

  // ==================== 状态同步、高度回报与格式状态灯 ====================
  function getMarkdown() {
    return isSourceMode ? sourceToMarkdown() : wysiwygToMarkdown();
  }

  function updateEmptyFlagImmediate() {
    const ed = activeEditor();
    const hasText = /[^\s\u200B]/.test(ed.textContent || '');
    const hasVisualBlock = !hasText && !isSourceMode && !!wysiwyg.querySelector('hr, table, .todo-item, pre, ul, ol, .inline-img-block');
    const empty = !hasText && !hasVisualBlock;
    if (wysiwyg.dataset.empty === String(empty) && source.dataset.empty === String(empty)) return empty;
    wysiwyg.setAttribute('data-empty', empty ? 'true' : 'false');
    source.setAttribute('data-empty', empty ? 'true' : 'false');
    return empty;
  }

  function reportHeight() {
    if (heightFrame) return;
    heightFrame = requestAnimationFrame(() => {
      heightFrame = 0;
      const h = Math.ceil(activeEditor().scrollHeight) + 2;
      // 自增高期间禁止 Chromium 为光标先滚动一帧，再被宿主扩容拉回。
      const scroll = !inline && (document.body.classList.contains('expanded-mode') || (h - 2 > maxHeight && innerHeight >= maxHeight - 2));
      const wasScrollable = document.body.classList.contains('scrollable');
      if (scroll !== wasScrollable) {
        document.body.classList.toggle('scrollable', scroll);
        if (scroll && document.activeElement === activeEditor())
          window.scrollTo(0, Math.max(0, getCaretViewportRect().y - innerHeight + 28));
      }
      if (h !== lastHeight) {
        lastHeight = h;
        post({type:'height', height:h});
      }
    });
  }

  function revealCaret(tail = false) {
    if (!inline) return;
    const version = documentId;
    requestAnimationFrame(() => {
      if (version === documentId && document.activeElement === activeEditor() && getSelection().isCollapsed)
        post({type:'caret', y:getCaretViewportRect().y, tail});
    });
  }

  document.addEventListener('wheel', e => {
    if (!inline || e.ctrlKey) return;
    e.preventDefault();
    post({type:'wheel', delta:e.deltaY * (e.deltaMode === 1 ? 22 : 1)});
  }, {passive:false});

  function notifyChange(typing = false) {
    if (suppressNotify) return;
    updateEmptyFlagImmediate();
    const md = getMarkdown();
    recordEdit(md, typing);
    reportHeight();
    revealCaret();
    if (md !== lastReportedMd) {
      lastReportedMd = md;
      post({ type: 'changed', markdown: md, wordCount: countWords(md) });
    }
    reportActiveFormat();
  }

  function reportActiveFormat() {
    if (isSourceMode) {
      const pos = getSourceCaretPosition();
      const lines = sourceToMarkdown().split('\n');
      const line = lines[Math.max(0, Math.min(pos.line, lines.length - 1))] || '';
      const heading = line.startsWith('### ') ? 3 : line.startsWith('## ') ? 2 : line.startsWith('# ') ? 1 : 0;
      const before = line.slice(0, pos.offset);
      const after = line.slice(pos.offset);
      const inPair = (open, close) => before.lastIndexOf(open) >= 0 && after.indexOf(close) >= 0;
      const hlMatch = before.match(/==(?:\[(yellow|green|blue|pink|purple)\])?[^=]*$/i);
      const hlColor = (hlMatch && after.includes('==')) ? (hlMatch[1] ? hlMatch[1].toLowerCase() : 'yellow') : '';
      post({
        type: 'format',
        bold: inPair('**', '**'),
        italic: false,
        underline: inPair('<u>', '</u>'),
        strike: inPair('~~', '~~'),
        highlight: hlColor.length > 0,
        highlightColor: hlColor,
        heading
      });
      return;
    }

    let bold = false, italic = false, underline = false, strike = false, highlightColor = pendingHighlightColor || '', heading = 0;
    try {
      bold = document.queryCommandState('bold');
      italic = document.queryCommandState('italic');
      underline = document.queryCommandState('underline');
      strike = document.queryCommandState('strikeThrough');
      const sel = window.getSelection();
      if (sel && sel.rangeCount > 0) {
        let cur = sel.anchorNode;
        while (cur && cur !== wysiwyg) {
          if (cur.nodeType === Node.ELEMENT_NODE) {
            if (cur.tagName === 'MARK' && pendingHighlightColor === null && !highlightColor) {
              highlightColor = cur.getAttribute('data-hl') || 'yellow';
            }
            if (cur.tagName === 'H1') heading = 1;
            else if (cur.tagName === 'H2') heading = 2;
            else if (cur.tagName === 'H3') heading = 3;
          }
          cur = cur.parentNode;
        }
      }
    } catch (_) {}
    post({ type: 'format', bold, italic, underline, strike, highlight: highlightColor.length > 0, highlightColor, heading });
  }

  // ==================== 视图切换 ====================
  function setMode(sourceMode, notify = true) {
    const next = !!sourceMode;
    if (next === isSourceMode) return;
    const md = getMarkdown();
    const points = selectionAt();
    pendingHighlightColor = null;
    typingEnd = null;
    suppressNotify = true;
    try {
      isSourceMode = next;
      closeTagPopup();
      if (isSourceMode) {
        wysiwyg.classList.add('hidden');
        source.classList.remove('hidden');
        renderSourceFromMarkdown(md);
        source.focus();
        restoreSelection(mapSelection(points, md, true));
      } else {
        source.classList.add('hidden');
        wysiwyg.classList.remove('hidden');
        wysiwyg.innerHTML = markdownToWysiwygHtml(md);
        wysiwyg.focus();
        restoreSelection(mapSelection(points, md, false));
      }
      current = snapshot(getMarkdown());
      updateEmptyFlagImmediate();
      reportHeight();
    } finally {
      suppressNotify = false;
    }
    reportActiveFormat();
    if (notify) post({ type: 'mode', isSourceMode });
  }

  function placeCaretAtEnd(el) {
    if (el === wysiwyg && el.lastElementChild) {
      // 图片删除按钮的 × 并非可编辑文本，文末非文本块需要独立落点。
      if (el.lastElementChild.matches('.inline-img-block,hr,table')) el.append(makeRow('p',''));
      const rows = rowsOf(el);
      caret(rows.length - 1, rows.at(-1).textContent.length);
      return;
    }
    const target = el;
    const sel = window.getSelection();
    const range = document.createRange();
    range.selectNodeContents(target);
    range.collapse(false);
    sel.removeAllRanges();
    sel.addRange(range);
  }

  // ==================== 排版视图块级互斥拆解与 Typora 触发 ====================
  function findCurrentBlock() {
    const sel = window.getSelection();
    if (!sel || sel.rangeCount === 0) return null;
    let node = sel.anchorNode;
    if (node === wysiwyg) {
      if (wysiwyg.children.length === 0) return null;
      const idx = Math.min(Math.max(0, sel.anchorOffset - 1), wysiwyg.children.length - 1);
      return wysiwyg.children[idx];
    }
    while (node && node.parentNode !== wysiwyg) node = node.parentNode;
    return node && node.nodeType === Node.ELEMENT_NODE ? node : null;
  }

  function rowKind(row) {
    if (row.matches('li')) return row.parentElement.localName;
    if (row.matches('.todo-item')) return 'todo';
    return row.localName;
  }

  function makeRow(kind, html, checked = false) {
    const row = document.createElement(kind === 'todo' ? 'div' : kind === 'ul' || kind === 'ol' ? 'li' : kind);
    if (kind === 'todo') {
      row.className = 'todo-item';
      row.dataset.checked = String(checked);
      row.innerHTML = '<input type="checkbox" contenteditable="false"' + (checked ? ' checked' : '') + '><span class="todo-text"></span>';
    }
    bodyOf(row).innerHTML = html || '<br>';
    return row;
  }

  // 以顶层块和直属列表项为单位重建受影响区域。先完成离线构造，再一次替换，
  // 避免浏览器在段落里生成嵌套列表，也避免移动旧 li 后因插入失败丢失正文。
  function replaceRows(first, last, replacements, points) {
    const rows = rowsOf(wysiwyg);
    const top = r => r.matches('li') ? r.parentElement : r;
    const start = top(rows[first]), end = top(rows[last]);
    const fragment = document.createDocumentFragment();
    function append(kind, node) {
      if (kind === 'ul' || kind === 'ol') {
        if (fragment.lastElementChild?.localName !== kind) fragment.append(document.createElement(kind));
        fragment.lastElementChild.append(node);
      } else fragment.append(node);
    }
    for (let i = 0; i < first; i++)
      if (top(rows[i]) === start) append(rowKind(rows[i]), rows[i].cloneNode(true));
    for (const [kind, node] of replacements) append(kind, node);
    for (let i = last + 1; i < rows.length && top(rows[i]) === end; i++)
      append(rowKind(rows[i]), rows[i].cloneNode(true));
    const range = document.createRange();
    range.setStartBefore(start);
    range.setEndAfter(end);
    range.deleteContents();
    range.insertNode(fragment);
    // 连续同类列表要共享编号和边界。
    for (const list of wysiwyg.querySelectorAll(':scope > ul, :scope > ol')) {
      const prev = list.previousElementSibling;
      if (prev?.localName === list.localName) {
        prev.append(...list.children);
        list.remove();
      }
    }
    restoreSelection(points);
  }

  function selectedLines(points) {
    const [a,b] = points;
    return [a.line, b.line > a.line && b.offset === 0 ? b.line - 1 : b.line];
  }

  function formatRows(target) {
    const rows = rowsOf(wysiwyg), points = selectionAt();
    if (!points) return;
    const [first,last] = selectedLines(points);
    const selected = rows.slice(first, last + 1);
    if (selected.some(row => row.matches('table,hr,pre,.inline-img-block'))) return;
    const kind = target === 'heading' ? ({h1:'h2',h2:'h3',h3:'p'}[rowKind(selected[0])] || 'h1')
      : selected.every(row => rowKind(row) === target) ? 'p' : target;
    replaceRows(first, last, selected.map(row => [kind, makeRow(kind, bodyOf(row).innerHTML, row.dataset.checked === 'true')]), points);
  }

  // 光标两侧分别保留原有行内格式；跨行替换只丢弃选中的部分。
  function replaceVisualSelection(parts, exitEmpty = false) {
    const points = selectionAt();
    if (!points) return;
    const [a,b] = points, rows = rowsOf(wysiwyg);
    const first = rows[a.line], last = rows[b.line];
    const kind = rowKind(first);
    const range = getSelection().getRangeAt(0);
    function edge(row, head) {
      const body = bodyOf(row), r = document.createRange();
      r.selectNodeContents(body);
      const node = head ? range.startContainer : range.endContainer;
      if (!body.contains(node)) return '';
      if (head) r.setEnd(node, range.startOffset);
      else r.setStart(node, range.endOffset);
      const div = document.createElement('div');
      div.append(r.cloneContents());
      return div.textContent || div.querySelector('br:not(:last-child)') ? div.innerHTML : '';
    }
    const left = edge(first, true), right = edge(last, false);
    if (exitEmpty && first === last && !left && !right) {
      replaceRows(a.line,b.line,[['p',makeRow('p','')]],null);
      caret(a.line,0);
      return;
    }
    const replacements = parts.map((part, i) => {
      const next = ['ol','ul','todo','blockquote'].includes(kind) || (!i && first.matches('h1,h2,h3')) ? kind : 'p';
      const html = (i ? '' : left) + escHtml(part) + (i === parts.length-1 ? right : '');
      return [next, makeRow(next, html, !i && first.dataset.checked === 'true')];
    });
    replaceRows(a.line,b.line,replacements,null);
    caret(a.line+parts.length-1, parts.at(-1).length + (parts.length === 1 ? a.offset : 0));
  }

  function buildInlineImageHtml(relPath, alt = '') {
    const safeRel = (relPath || '').replace(/\\/g, '/').replace(/^\/+/, '');
    const fileName = safeRel.startsWith('assets/') ? safeRel.slice(7) : safeRel;
    const url = 'https://qbox-assets.local/' + encodeURI(fileName);
    return '<div class="inline-img-block" contenteditable="false" data-src="' + escHtml(safeRel) + '" data-alt="' + escHtml(alt) + '"><img src="' + url + '" alt="' + escHtml(alt) + '"><button type="button" class="inline-img-del" title="移除图片">&times;</button></div>';
  }

  function insertInlineImageAtCaret(relPath) {
    const safeRel = (relPath || '').replace(/\\/g, '/').trim();
    if (!safeRel || safeRel.includes('..')) return;
    rememberSelection();
    if (isSourceMode) {
      source.focus({ preventScroll: true });
      const pos = getSourceCaretPosition();
      const lines = sourceToMarkdown().split('\n');
      const idx = Math.max(0, Math.min(pos.line, lines.length - 1));
      const token = '![](' + safeRel + ')';
      if ((lines[idx] || '').trim() === '') {
        lines.splice(idx, 1, token, '');
        renderSourceFromMarkdown(lines.join('\n'));
        setSourceCaretPosition(idx + 1, 0);
      } else {
        lines.splice(idx + 1, 0, token, '');
        renderSourceFromMarkdown(lines.join('\n'));
        setSourceCaretPosition(idx + 2, 0);
      }
      notifyChange();
      return;
    }

    wysiwyg.focus({ preventScroll: true });
    if (!selectionAt()) placeCaretAtEnd(wysiwyg);
    const wrap = document.createElement('div');
    wrap.innerHTML = buildInlineImageHtml(safeRel, '');
    const imgBlock = wrap.firstElementChild;
    const after = makeRow('p', '');
    const block = findCurrentBlock();
    if (block) {
      if ((block.tagName === 'P' || block.tagName === 'DIV') && !block.classList.contains('todo-item') && !block.classList.contains('inline-img-block') && (block.textContent || '').replace(/\u200B/g, '').trim() === '') {
        wysiwyg.replaceChild(imgBlock, block);
      } else {
        block.after(imgBlock);
      }
    } else {
      wysiwyg.appendChild(imgBlock);
    }
    imgBlock.after(after);
    placeCaretAtEnd(after);
    notifyChange();
  }

  function insertCodeBlockInWysiwyg(lang = '') {
    const selected = selectionAt();
    if (selected && ['ul','ol','todo'].includes(rowKind(rowsOf(wysiwyg)[selected[0].line]))) formatRows('p');
    const block = findCurrentBlock();
    // 已在代码块内点击代码块按钮时，不再紧贴堆叠第二个空代码块：空块直接还原普通段落，非空块跳出到下方段落。
    if (block && block.tagName === 'PRE') {
      const raw = extractLineText(bodyOf(block));
      const p = makeRow('p', '');
      if (!raw.trim()) {
        wysiwyg.replaceChild(p, block);
      } else {
        block.after(p);
      }
      placeCaretAtEnd(p);
      return;
    }
    const pre = document.createElement('pre');
    pre.className = 'code-block';
    pre.setAttribute('data-lang', lang);
    const code = document.createElement('code');
    const codeAnchor = document.createTextNode('\u200B');
    code.appendChild(codeAnchor);
    pre.appendChild(code);
    const after = document.createElement('p');
    after.innerHTML = '<br>';
    if (block) {
      if ((block.textContent || '').replace(/\u200B/g, '').trim() === '') {
        wysiwyg.replaceChild(pre, block);
      } else {
        block.after(pre);
      }
    } else {
      wysiwyg.appendChild(pre);
    }
    pre.after(after);
    const sel = window.getSelection();
    const r = document.createRange();
    r.setStart(codeAnchor, 1);
    r.collapse(true);
    sel.removeAllRanges();
    sel.addRange(r);
  }

  function tryTyporaBlockTriggerOnSpace(e) {
    const sel = window.getSelection();
    if (!sel || !sel.isCollapsed || sel.rangeCount === 0) return false;
    const block = findCurrentBlock();
    if (!block || (block.tagName !== 'P' && block.tagName !== 'DIV') || block.classList.contains('todo-item')) return false;

    const r = sel.getRangeAt(0);
    const pre = document.createRange();
    pre.selectNodeContents(block);
    pre.setEnd(r.startContainer, r.startOffset);
    const before = pre.toString().replace(/\u200B/g, '');

    let action = null;
    if (before === '#') action = () => formatRows('h1');
    else if (before === '##') action = () => formatRows('h2');
    else if (before === '###') action = () => formatRows('h3');
    else if (before === '>') action = () => formatRows('blockquote');
    else if (before === '-' || before === '*') action = () => formatRows('ul');
    else if (before === '1.') action = () => formatRows('ol');
    else if (before === '[]' || before === '[ ]') action = () => formatRows('todo');

    if (!action) return false;
    e.preventDefault();
    closeTagPopup();
    pre.deleteContents();
    if (block.innerHTML === '') block.innerHTML = '<br>';
    action();
    notifyChange();
    return true;
  }

  function tryTyporaInlineAndTagTrigger() {
    if (isComposing || isSourceMode) return;
    const sel = window.getSelection();
    if (!sel || !sel.isCollapsed || sel.rangeCount === 0) return;
    const node = sel.anchorNode;
    if (!node || node.nodeType !== Node.TEXT_NODE) return;
    if (node.parentElement && node.parentElement.closest('pre.code-block, code, .note-tag')) return;

    const text = node.nodeValue;
    const offset = sel.anchorOffset;
    const before = text.slice(0, offset);

    // 1. 手打 #标签 后按空格或中文标点时实时着色
    const tagMatch = before.match(/(?:^|[\s\u00A0(（【])(#[\p{L}\p{N}_/\-]+)([\s\u00A0,，.。!！?？;；:：])$/u);
    if (tagMatch) {
      const tagStr = tagMatch[1];
      const trailing = tagMatch[2];
      const tagStart = offset - tagStr.length - trailing.length;
      const prefix = text.slice(0, tagStart);
      const suffix = text.slice(offset);
      const parent = node.parentNode;

      const span = document.createElement('span');
      span.className = 'note-tag';
      span.textContent = tagStr;
      const afterText = document.createTextNode(trailing + suffix);

      if (prefix) parent.insertBefore(document.createTextNode(prefix), node);
      parent.insertBefore(span, node);
      parent.insertBefore(afterText, node);
      parent.removeChild(node);

      const range = document.createRange();
      range.setStart(afterText, trailing.length);
      range.collapse(true);
      sel.removeAllRanges();
      sel.addRange(range);
      notifyChange();
      return;
    }

    // 2. Typora 行内语法即时渲染
    const patterns = [
      { re: /\*\*([^*\n]+)\*\*$/, tag: 'strong' },
      { re: /==([^=\n]+)==$/, tag: 'mark', isHl: true },
      { re: /~~([^~\n]+)~~$/, tag: 'del' },
      { re: /`([^`\n]+)`$/, tag: 'code' },
      { re: /(?:^|[^*])\*([^*\s][^*\n]*?)\*$/, tag: 'em', singleStar: true }
    ];

    for (const p of patterns) {
      const m = before.match(p.re);
      if (!m) continue;
      let matchLen = m[0].length;
      if (p.singleStar && !m[0].startsWith('*')) matchLen -= 1;
      const startIdx = offset - matchLen;
      const prefix = text.slice(0, startIdx);
      const suffix = text.slice(offset);

      const parent = node.parentNode;
      const el = document.createElement(p.tag);
      if (p.isHl) {
        const hl = parseHighlightToken(m[1]);
        el.setAttribute('data-hl', hl.color);
        el.textContent = hl.inner;
      } else {
        el.textContent = m[1];
      }
      const afterText = document.createTextNode(suffix || '\u200B');

      if (prefix) parent.insertBefore(document.createTextNode(prefix), node);
      parent.insertBefore(el, node);
      parent.insertBefore(afterText, node);
      parent.removeChild(node);

      const range = document.createRange();
      range.setStart(afterText, suffix ? 0 : 1);
      range.collapse(true);
      sel.removeAllRanges();
      sel.addRange(range);
      notifyChange();
      return;
    }
  }

  // ==================== 统一命令入口 ====================
  function execCommandInSource(cmd, arg) {
    source.focus();
    const sel = window.getSelection();
    if (!sel || sel.rangeCount === 0) setSourceCaretPosition(0, 0);
    const pos = getSourceCaretPosition();
    const selectedText = sel.toString();

    function wrapSelection(open, close) {
      if (selectedText) {
        document.execCommand('insertText', false, open + selectedText + close);
        const afterMd = sourceToMarkdown();
        const afterPos = getSourceCaretPosition();
        renderSourceFromMarkdown(afterMd);
        setSourceCaretPosition(afterPos.line, afterPos.offset);
      } else {
        document.execCommand('insertText', false, open + close);
        const afterPos = getSourceCaretPosition();
        const afterMd = sourceToMarkdown();
        renderSourceFromMarkdown(afterMd);
        setSourceCaretPosition(afterPos.line, Math.max(0, afterPos.offset - close.length));
      }
      notifyChange();
    }

    function toggleLinePrefix(prefix, cycleHeadings = false) {
      const lines = sourceToMarkdown().split('\n');
      const points = selectionAt(source) || [pos,pos];
      const [first,last] = selectedLines(points);
      const marker = /^(?:[-*] \[[ xX]\] |[-*] |\d+\. |#{1,3} |> )/;
      const old = lines.slice(first,last+1).map(line => line.match(marker)?.[0] || '');
      const same = old.every(mark => prefix === '1. ' ? /^\d+\. /.test(mark) :
        prefix === '- [ ] ' ? /^[-*] \[/.test(mark) : prefix === '- ' ? /^[-*] $/.test(mark) : mark === prefix);
      for (let i=first; i<=last; i++) {
        const prev = old[i-first];
        const next = cycleHeadings ? ({'# ':'## ', '## ':'### ', '### ':''}[old[0]] ?? '# ')
          : same ? '' : prefix === '1. ' ? (i-first+1) + '. ' : prefix;
        lines[i] = next + lines[i].slice(prev.length);
        for (const point of points)
          if (point.line === i) point.offset = next.length + Math.max(0,point.offset-prev.length);
      }
      renderSourceFromMarkdown(lines.join('\n'));
      restoreSelection(points);
      notifyChange();
    }

    switch (cmd) {
      case 'bold': wrapSelection('**', '**'); break;
      case 'italic': wrapSelection('*', '*'); break;
      case 'underline': wrapSelection('<u>', '</u>'); break;
      case 'strike': wrapSelection('~~', '~~'); break;
      case 'highlight': {
        const color = (arg || '').toLowerCase();
        if (!color) {
          // 清除选中或当前行的外层高亮标记
          const lines = sourceToMarkdown().split('\n');
          const idx = Math.max(0, Math.min(pos.line, lines.length - 1));
          const cleaned = lines[idx].replace(/==(?:\[(?:yellow|green|blue|pink|purple)\])?([^=]+)==/gi, '$1');
          if (cleaned !== lines[idx]) {
            lines[idx] = cleaned;
            const nextMd = lines.join('\n');
            renderSourceFromMarkdown(nextMd);
            setSourceCaretPosition(idx, Math.min(pos.offset, cleaned.length));
            notifyChange();
          }
          break;
        }
        const open = color === 'yellow' ? '==' : '==[' + color + ']';
        wrapSelection(open, '==');
        break;
      }
      case 'inlineCode': wrapSelection('`', '`'); break;
      case 'heading': {
        if (arg === '1') toggleLinePrefix('# ');
        else if (arg === '2') toggleLinePrefix('## ');
        else if (arg === '3') toggleLinePrefix('### ');
        else if (arg === '0') {
          // 显式切回正文：仅剥离标题前缀
          const lines = sourceToMarkdown().split('\n');
          const points = selectionAt(source) || [pos, pos];
          const [first, last] = selectedLines(points);
          for (let i = first; i <= last; i++) {
            const m = lines[i].match(/^#{1,3} /);
            if (!m) continue;
            lines[i] = lines[i].slice(m[0].length);
            for (const point of points)
              if (point.line === i) point.offset = Math.max(0, point.offset - m[0].length);
          }
          renderSourceFromMarkdown(lines.join('\n'));
          restoreSelection(points);
          notifyChange();
        } else {
          toggleLinePrefix('', true);
        }
        break;
      }
      case 'bullet': toggleLinePrefix('- '); break;
      case 'ordered': toggleLinePrefix('1. '); break;
      case 'todo': toggleLinePrefix('- [ ] '); break;
      case 'quote': toggleLinePrefix('> '); break;
      case 'codeblock': {
        const beforeMd = sourceToMarkdown();
        const lines = beforeMd.split('\n');
        const idx = Math.max(0, Math.min(pos.line, lines.length - 1));
        const insertAt = (lines[idx] || '').trim() === '' ? idx : idx + 1;
        if ((lines[idx] || '').trim() === '') lines.splice(idx, 1, '```', '', '```');
        else lines.splice(insertAt, 0, '```', '', '```');
        const nextMd = lines.join('\n');
        renderSourceFromMarkdown(nextMd);
        // 精确将光标放到代码块内部空行
        setSourceCaretPosition(insertAt + 1, 0);
        notifyChange();
        break;
      }
      case 'tag':
        requestTagPopup(false, '');
        break;
      case 'toggleMode':
        setMode(!isSourceMode);
        break;
    }
  }

  function executeCommand(cmd, arg) {
    if (cmd === 'toggleMode') { setMode(!isSourceMode); return; }
    rememberSelection();
    if (isSourceMode) { execCommandInSource(cmd, arg); return; }

    wysiwyg.focus({ preventScroll: true });
    switch (cmd) {
      case 'bold': document.execCommand('bold'); break;
      case 'italic': document.execCommand('italic'); break;
      case 'underline': document.execCommand('underline'); break;
      case 'strike': document.execCommand('strikeThrough'); break;
      case 'highlight': applyHighlightInWysiwyg((arg || '').toLowerCase()); break;
      case 'inlineCode': {
        const sel = window.getSelection();
        if (sel && !sel.isCollapsed) {
          document.execCommand('insertHTML', false, '<code>' + escHtml(sel.toString()) + '</code>');
        }
        break;
      }
      case 'heading': {
        const target = arg === '1' ? 'h1' : arg === '2' ? 'h2' : arg === '3' ? 'h3' : arg === '0' ? 'p' : 'heading';
        formatRows(target);
        break;
      }
      case 'bullet': formatRows('ul'); break;
      case 'ordered': formatRows('ol'); break;
      case 'todo': formatRows('todo'); break;
      case 'quote': formatRows('blockquote'); break;
      case 'codeblock': insertCodeBlockInWysiwyg(); break;
      case 'tag': requestTagPopup(false, ''); return;
    }
    notifyChange();
  }

  // ==================== #标签 弹窗桥接（由 WPF 顶层 Popup 渲染，永不裁剪） ====================
  function getCaretViewportRect() {
    const sel = window.getSelection();
    if (sel && sel.rangeCount > 0) {
      const r = sel.getRangeAt(0).cloneRange();
      const rect = r.getBoundingClientRect();
      if (rect && (rect.height > 0 || rect.left > 0 || rect.top > 0)) {
        return { x: rect.left, y: rect.top, h: Math.max(18, rect.height) };
      }
      if (r.startContainer && r.startContainer.nodeType === Node.ELEMENT_NODE) {
        const er = r.startContainer.getBoundingClientRect();
        return { x: er.left, y: er.top, h: 20 };
      }
    }
    return { x: 8, y: 4, h: 20 };
  }

  function requestTagPopup(fromTypedHash, query) {
    const rect = getCaretViewportRect();
    post({
      type: 'tagPopup',
      open: true,
      x: rect.x,
      y: rect.y,
      lineHeight: rect.h,
      query: query || '',
      fromTypedHash: !!fromTypedHash
    });
  }

  function closeTagPopup() {
    if (tagPopupOpen) {
      tagPopupOpen = false;
      post({ type: 'tagPopup', open: false });
    }
  }

  function insertSelectedTag(tagName, fromTypedHash) {
    const ed = activeEditor();
    ed.focus();
    const sel = window.getSelection();
    if (fromTypedHash && sel && sel.isCollapsed && sel.rangeCount > 0) {
      const node = sel.anchorNode;
      if (node && node.nodeType === Node.TEXT_NODE) {
        const before = node.nodeValue.slice(0, sel.anchorOffset);
        const hashIdx = before.lastIndexOf('#');
        if (hashIdx >= 0) {
          const r = document.createRange();
          r.setStart(node, hashIdx);
          r.setEnd(node, sel.anchorOffset);
          sel.removeAllRanges();
          sel.addRange(r);
        }
      }
    }
    if (isSourceMode) {
      document.execCommand('insertText', false, '#' + tagName + ' ');
      refreshSourceHighlightPreservingCaret();
    } else {
      document.execCommand('insertHTML', false, '<span class="note-tag">#' + escHtml(tagName) + '</span>&nbsp;');
    }
    notifyChange();
  }

  function checkTagTriggerAfterInput() {
    const sel = window.getSelection();
    if (!sel || !sel.isCollapsed || sel.rangeCount === 0) { closeTagPopup(); return; }
    const node = sel.anchorNode;
    if (!node || node.nodeType !== Node.TEXT_NODE) { closeTagPopup(); return; }
    const before = node.nodeValue.slice(0, sel.anchorOffset);
    const m = before.match(/(?:^|[\s\u00A0(（【])#([\p{L}\p{N}_/\-]*)$/u);
    if (m) {
      requestTagPopup(true, m[1]);
    } else if (tagPopupOpen) {
      closeTagPopup();
    }
  }

  // ==================== 事件绑定 ====================
  function onKeyDown(e) {
    if (e.isComposing || isComposing) return;
    if (tagPopupOpen) {
      if (e.key === 'ArrowDown' || e.key === 'ArrowUp' || e.key === 'Enter' || e.key === 'Escape') {
        e.preventDefault();
        post({ type: 'tagNav', key: e.key });
        return;
      }
    }

    // 拦截浏览器刷新/打印/开发者工具等快捷键，同时保持方向键与编辑键畅通
    rememberSelection();
    if (e.key === 'F5' || e.key === 'F12') { e.preventDefault(); return; }
    if (e.ctrlKey && !e.altKey) {
      const k = e.key.toLowerCase();
      if (k === 'r' || k === 'p' || (e.shiftKey && (k === 'i' || k === 'j' || k === 'c'))) { e.preventDefault(); return; }
      if (e.key === 'Enter') { e.preventDefault(); post({ type: 'submit' }); return; }
      if (e.key === '/' || e.code === 'Slash') { e.preventDefault(); setMode(!isSourceMode); return; }
      if (k === 'f') { e.preventDefault(); post({ type: 'search' }); return; }
      if (k === 'b') { e.preventDefault(); executeCommand('bold'); return; }
      if (k === 'i') { e.preventDefault(); executeCommand('italic'); return; }
      if (k === 'u') { e.preventDefault(); executeCommand('underline'); return; }
      if (e.shiftKey && k === 'e') { e.preventDefault(); post({ type: 'toggleExpand' }); return; }
      if (k === 'e') { e.preventDefault(); executeCommand('inlineCode'); return; }
      if (e.shiftKey && k === 'h') { e.preventDefault(); executeCommand('highlight', 'yellow'); return; }
      if (e.shiftKey && k === 'x') { e.preventDefault(); executeCommand('strike'); return; }
      if ((k === 'z' || k === 'y') && !isComposing) {
        e.preventDefault();
        stepHistory(k === 'y' || e.shiftKey);
        return;
      }
    }

    if (e.key === 'Escape') {
      e.preventDefault();
      post({ type: 'escape' });
      return;
    }

    if (!isSourceMode && !isComposing) {
      if (e.key === 'Backspace' || e.key === 'Delete') {
        const points = selectionAt();
        const sel = getSelection();
        if (points && !sel.isCollapsed) {
          const rows = rowsOf(wysiwyg);
          const [a,b] = points;
          // 全选后删除会让 Chromium 留下没有复选框和正文容器的待办外壳。
          if (a.line === 0 && a.offset === 0 && b.line === rows.length - 1 &&
              b.offset === rows[b.line].textContent.length) {
            e.preventDefault();
            wysiwyg.replaceChildren(makeRow('p',''));
            caret(0,0);
            notifyChange();
            return;
          }
          if (a.line !== b.line && rows.slice(a.line,b.line+1).every(row => !row.matches('pre,table,hr'))) {
            e.preventDefault();
            replaceVisualSelection(['']);
            notifyChange();
            return;
          }
        }
        if (e.key === 'Backspace' && points && sel.isCollapsed && points[0].offset === 0) {
          const curRow = rowsOf(wysiwyg)[points[0].line];
          if (curRow?.matches('li')) {
            e.preventDefault();
            formatRows('p');
            notifyChange();
            return;
          }
          // 空代码块按退格直接还原为普通段落，避免留下删不掉的扁平空壳。
          if (curRow?.matches('pre') && !extractLineText(bodyOf(curRow))) {
            e.preventDefault();
            const p = makeRow('p', '');
            wysiwyg.replaceChild(p, curRow);
            caret(points[0].line, 0);
            notifyChange();
            return;
          }
          // 紧跟在行内图片块后的段落行首按退格时，直接移除该行内图片块。
          if (curRow?.previousElementSibling?.classList?.contains('inline-img-block')) {
            e.preventDefault();
            curRow.previousElementSibling.remove();
            notifyChange();
            return;
          }
        }
        if (e.key === 'Backspace' && points && sel.isCollapsed) {
          const curRow = rowsOf(wysiwyg)[points[0].line];
          if (curRow?.matches('pre') && !extractLineText(bodyOf(curRow))) {
            e.preventDefault();
            const p = makeRow('p', '');
            wysiwyg.replaceChild(p, curRow);
            caret(points[0].line, 0);
            notifyChange();
            return;
          }
        }
      }
      // 透明吞掉前方的不可见 \u200B，避免按退格键第一下没反应
      if (e.key === 'Backspace') {
        const sel = window.getSelection();
        if (sel && sel.isCollapsed && sel.rangeCount > 0) {
          const node = sel.anchorNode;
          const off = sel.anchorOffset;
          if (node && node.nodeType === Node.TEXT_NODE && off > 0 && node.nodeValue[off - 1] === '\u200B') {
            node.deleteData(off - 1, 1);
          }
        }
      }

      if (e.key === ' ' && tryTyporaBlockTriggerOnSpace(e)) return;

      // 软换行若留在同一个 P 内，随后的列表命令会误改上一行。
      if (e.key === 'Enter' && e.shiftKey && findCurrentBlock()?.matches('p')) {
        e.preventDefault();
        replaceVisualSelection(['','']);
        notifyChange();
        return;
      }
      if (e.key === 'Enter' && !e.shiftKey) {
        const block = findCurrentBlock();
        if (block) {
          const text = (block.textContent || '').replace(/\u200B/g, '').trim();
          if ((block.tagName === 'P' || block.tagName === 'DIV') && !block.classList.contains('todo-item')) {
            if (text.startsWith('```')) {
              e.preventDefault();
              const lang = text.slice(3).trim();
              block.innerHTML = '';
              insertCodeBlockInWysiwyg(lang);
              notifyChange();
              return;
            }
            if (/^(---|___|\*\*\*)$/.test(text)) {
              e.preventDefault();
              const hr = document.createElement('hr');
              const p = document.createElement('p');
              p.innerHTML = '<br>';
              wysiwyg.replaceChild(hr, block);
              hr.after(p);
              placeCaretAtEnd(p);
              notifyChange();
              return;
            }
          }
          if (block.tagName === 'PRE') {
            e.preventDefault();
            const code = block.querySelector('code') || block;
            const raw = extractLineText(code);
            const points = selectionAt();
            if (!points || points[0].line !== points[1].line) return;
            const [a,b] = points;
            if (a.offset === raw.length && (raw.endsWith('\n') || !raw)) {
              const trimmedCode = raw.endsWith('\n') ? raw.slice(0, -1) : '';
              if (!trimmedCode) {
                // 空代码块按回车退出时直接转为普通段落，不留下塌陷空框。
                const p = makeRow('p', '');
                wysiwyg.replaceChild(p, block);
                caret(a.line, 0);
              } else {
                code.textContent = trimmedCode;
                let p = block.nextElementSibling;
                if (!p?.matches('p') || p.textContent) {
                  p = makeRow('p','');
                  block.after(p);
                }
                caret(a.line+1,0);
              }
            } else {
              // 统一使用换行字符，避免 Chromium 插入 BR 后 textContent 检测不到空行。
              code.textContent = raw.slice(0,a.offset) + '\n' + raw.slice(b.offset);
              // 行尾的占位 BR 使 Chromium 能将下一次输入放在换行符之后。
              if (code.textContent.endsWith('\n')) code.append(document.createElement('br'));
              caret(a.line,a.offset+1);
            }
            notifyChange();
            return;
          }
          if (block.matches('.todo-item,ul,ol')) {
            e.preventDefault();
            replaceVisualSelection(['',''],true);
            notifyChange();
            return;
          }
          if (block.tagName === 'H1' || block.tagName === 'H2' || block.tagName === 'H3') {
            // 标题末尾回车恢复普通段落，避免新行继续黏在标题字号
            const sel = window.getSelection();
            if (sel && sel.isCollapsed && sel.rangeCount > 0) {
              const tailR = document.createRange();
              tailR.setStart(sel.anchorNode, sel.anchorOffset);
              tailR.setEnd(block, block.childNodes.length);
              if (tailR.toString().replace(/\u200B/g, '').length === 0) {
                e.preventDefault();
                const p = document.createElement('p');
                p.innerHTML = '<br>';
                block.after(p);
                placeCaretAtEnd(p);
                notifyChange();
                return;
              }
            }
          }
          if (block.tagName === 'BLOCKQUOTE' && text === '') {
            e.preventDefault();
            formatRows('p');
            notifyChange();
            return;
          }
        }
      }

      if (e.key === 'Backspace') {
        const block = findCurrentBlock();
        if (block && (block.tagName === 'H1' || block.tagName === 'H2' || block.tagName === 'H3')) {
          const sel = window.getSelection();
          if (sel && sel.isCollapsed && sel.rangeCount > 0) {
            const pre = document.createRange();
            pre.selectNodeContents(block);
            pre.setEnd(sel.anchorNode, sel.anchorOffset);
            if (pre.toString().replace(/\u200B/g, '').length === 0) {
              e.preventDefault();
              const p = document.createElement('p');
              p.innerHTML = block.innerHTML || '<br>';
              wysiwyg.replaceChild(p, block);
              const r = document.createRange();
              r.setStart(p, 0);
              r.collapse(true);
              sel.removeAllRanges();
              sel.addRange(r);
              notifyChange();
              return;
            }
          }
        }
        if (block && block.classList.contains('todo-item')) {
          const txtEl = block.querySelector('.todo-text');
          const sel = window.getSelection();
          if (txtEl && sel && sel.isCollapsed && sel.anchorOffset === 0) {
            const pre = document.createRange();
            pre.selectNodeContents(txtEl);
            pre.setEnd(sel.anchorNode, sel.anchorOffset);
            if (pre.toString().replace(/\u200B/g, '').length === 0) {
              e.preventDefault();
              const p = document.createElement('p');
              p.innerHTML = txtEl.innerHTML || '<br>';
              wysiwyg.replaceChild(p, block);
              const r = document.createRange();
              r.setStart(p, 0);
              r.collapse(true);
              sel.removeAllRanges();
              sel.addRange(r);
              notifyChange();
              return;
            }
          }
        }
      }
    }

    if (isSourceMode && !isComposing && e.key === 'Enter') {
      e.preventDefault();
      const pos = selectionAt(source)?.[0] || getSourceCaretPosition();
      const beforeMd = sourceToMarkdown();
      const lines = beforeMd.split('\n');
      const idx = Math.max(0, Math.min(pos.line, lines.length - 1));
      const cur = lines[idx] || '';
      const head = cur.slice(0, pos.offset);
      // 回车替换整个选区，末行只保留选区之后的文字。
      const end = selectionAt(source)?.[1] || pos;
      const tail = (lines[end.line] || '').slice(end.offset);
      lines.splice(idx+1, end.line-idx);

      const todoEmpty = head.match(/^\s*[-*]\s+\[[ xX]\]\s*$/) && tail.trim() === '';
      const listEmpty = head.match(/^\s*(?:[-*]|\d+\.)\s*$/) && tail.trim() === '';
      const quoteEmpty = head.match(/^\s*>\s*$/) && tail.trim() === '';
      if (!e.shiftKey && (todoEmpty || listEmpty || quoteEmpty)) {
        lines[idx] = '';
        const nextMd = lines.join('\n');
        renderSourceFromMarkdown(nextMd);
        setSourceCaretPosition(idx, 0);
        notifyChange();
        return;
      }

      let nextPrefix = '';
      const tm = head.match(/^(\s*[-*]\s+)\[[ xX]\]\s/);
      const um = !tm && head.match(/^(\s*[-*]\s+)/);
      const om = head.match(/^(\s*)(\d+)\.\s+/);
      const qm = head.match(/^(\s*>\s+)/);
      if (tm) nextPrefix = tm[1] + '[ ] ';
      else if (um) nextPrefix = um[1];
      else if (om) nextPrefix = om[1] + (parseInt(om[2], 10) + 1) + '. ';
      else if (qm) nextPrefix = qm[1];

      if (e.shiftKey) nextPrefix = '';
      lines[idx] = head;
      lines.splice(idx + 1, 0, nextPrefix + tail);
      const nextMd = lines.join('\n');
      renderSourceFromMarkdown(nextMd);
      setSourceCaretPosition(idx + 1, nextPrefix.length);
      notifyChange();
      return;
    }
  }

  function handlePaste(e) {
    const dt = e.clipboardData;
    if (!dt) return;
    const text = dt.getData('text/plain') || '';
    // 仅当剪贴板没有纯文本且包含图片对象时才走贴图通道，避免微信/Word 等图文混合剪贴板吞掉纯文本粘贴。
    if (!text && dt.items) {
      for (const item of dt.items) {
        if (item.type && item.type.startsWith('image/')) {
          e.preventDefault();
          post({ type: 'pasteImage' });
          return;
        }
      }
    }
    e.preventDefault();
    if (!text) return;
    rememberSelection();
    const pasteLines = text.replace(/\r\n/g, '\n').replace(/\r/g, '\n').split('\n');

    if (isSourceMode) {
      const [startPos,endPos] = selectionAt(source) || [getSourceCaretPosition(),getSourceCaretPosition()];
      const lines = sourceToMarkdown().split('\n');
      const sIdx = Math.max(0, Math.min(startPos.line, lines.length - 1));
      const eIdx = Math.max(sIdx, Math.min(endPos.line, lines.length - 1));
      const head = (lines[sIdx] || '').slice(0, startPos.offset);
      const tail = (lines[eIdx] || '').slice(endPos.offset);
      const replaceCount = eIdx - sIdx + 1;

      if (pasteLines.length === 1) {
        lines.splice(sIdx, replaceCount, head + pasteLines[0] + tail);
        const nextMd = lines.join('\n');
        renderSourceFromMarkdown(nextMd);
        setSourceCaretPosition(sIdx, head.length + pasteLines[0].length);
      } else {
        const first = head + pasteLines[0];
        const last = pasteLines[pasteLines.length - 1] + tail;
        const mid = pasteLines.slice(1, -1);
        lines.splice(sIdx, replaceCount, first, ...mid, last);
        const nextMd = lines.join('\n');
        renderSourceFromMarkdown(nextMd);
        setSourceCaretPosition(sIdx + pasteLines.length - 1, pasteLines[pasteLines.length - 1].length);
      }
      notifyChange();
      return;
    }

    // WYSIWYG 粘贴兜底：若选区尚未落在有效行内，先恢复到文末，确保 Ctrl+V 永不静默失效。
    if (!selectionAt()) placeCaretAtEnd(wysiwyg);
    const curBlock = findCurrentBlock();
    const curPoints = selectionAt();
    if (curBlock?.matches('pre') && curPoints && curPoints[0].line === curPoints[1].line) {
      const code = bodyOf(curBlock), raw = extractLineText(code);
      const [a,b] = curPoints;
      const inserted = pasteLines.join('\n');
      code.textContent = raw.slice(0,a.offset) + inserted + raw.slice(b.offset);
      if (!code.textContent) code.innerHTML = '<br>';
      else if (code.textContent.endsWith('\n')) code.append(document.createElement('br'));
      caret(a.line,a.offset+inserted.length);
      notifyChange();
      return;
    }
    if (pasteLines.length === 1) {
      if (!document.execCommand('insertText', false, pasteLines[0])) {
        replaceVisualSelection(pasteLines);
      }
      notifyChange();
      return;
    }
    if (curBlock?.matches('table')) {
      document.execCommand('insertText', false, text);
    } else {
      replaceVisualSelection(pasteLines);
    }
    notifyChange();
  }

  [wysiwyg, source].forEach(ed => {
    ed.addEventListener('compositionstart', () => {
      isComposing = true;
      updateEmptyFlagImmediate();
    });
    ed.addEventListener('compositionend', e => {
      isComposing = false;
      if (isSourceMode) {
        refreshSourceHighlightPreservingCaret();
      } else {
        if (pendingHighlightColor && e.data) applyPendingHighlightToInsertedText(e.data);
        tryTyporaInlineAndTagTrigger();
      }
      checkTagTriggerAfterInput();
      notifyChange();
    });
    ed.addEventListener('beforeinput', e => {
      if (e.inputType === 'historyUndo' || e.inputType === 'historyRedo') {
        e.preventDefault();
        stepHistory(e.inputType === 'historyRedo');
      } else rememberSelection();
    });
    ed.addEventListener('keydown', onKeyDown);
    ed.addEventListener('paste', handlePaste);
    ed.addEventListener('input', e => {
      if (e.target.type === 'checkbox') return;
      if (!isSourceMode && !isComposing) {
        for (const row of wysiwyg.querySelectorAll(':scope > .todo-item')) {
          if (!row.querySelector(':scope > input')) {
            row.classList.remove('todo-item');
            row.removeAttribute('data-checked');
          }
        }
      }
      // 即使处于中文输入法组词中，也立即隐藏占位提示词并实时更新预估字数，杜绝文字与提示重叠
      if (isComposing) {
        updateEmptyFlagImmediate();
        reportHeight();
        const liveText = (activeEditor().textContent || '').replace(/\u200B/g, '').replace(/\s+/g, '');
        post({ type: 'wordCount', wordCount: liveText.length });
        return;
      }
      if (isSourceMode) {
        refreshSourceHighlightPreservingCaret();
      } else {
        if (pendingHighlightColor && e.data && e.inputType === 'insertText') {
          applyPendingHighlightToInsertedText(e.data);
        }
        tryTyporaInlineAndTagTrigger();
      }
      checkTagTriggerAfterInput();
      notifyChange(e.inputType === 'insertText');
    });
    ed.addEventListener('keyup', e => {
      if (e.key.startsWith('Arrow') || e.key === 'Home' || e.key === 'End') revealCaret();
    });
    ed.addEventListener('focus', () => post({ type: 'focus', focused: true }));
    ed.addEventListener('blur', () => post({ type: 'focus', focused: false }));
  });

  // 鼠标点击或方向键移到别处时清除一次性 pendingHighlightColor，确保工具栏灯与光标真实位置一致
  wysiwyg.addEventListener('mousedown', () => { pendingHighlightColor = null; });
  wysiwyg.addEventListener('keyup', e => {
    if (e.key === 'ArrowLeft' || e.key === 'ArrowRight' || e.key === 'ArrowUp' || e.key === 'ArrowDown') {
      pendingHighlightColor = null;
    }
  });

  wysiwyg.addEventListener('click', e => {
    const delBtn = e.target?.closest?.('.inline-img-del');
    if (delBtn) {
      e.preventDefault();
      e.stopPropagation();
      const box = delBtn.closest('.inline-img-block');
      if (box) {
        rememberSelection();
        const nextFocus = box.nextElementSibling || box.previousElementSibling;
        box.remove();
        if (!wysiwyg.firstElementChild) wysiwyg.appendChild(makeRow('p', ''));
        if (nextFocus && !nextFocus.classList.contains('inline-img-block')) placeCaretAtEnd(nextFocus);
        else placeCaretAtEnd(wysiwyg);
        notifyChange();
      }
      return;
    }
    const imgEl = e.target?.closest?.('.inline-img-block img');
    if (imgEl) {
      const box = imgEl.closest('.inline-img-block');
      const src = box?.getAttribute('data-src');
      if (src) post({ type: 'previewImage', src });
    }
  });

  wysiwyg.addEventListener('change', e => {
    if (e.target && e.target.type === 'checkbox') {
      const row = e.target.closest('.todo-item');
      if (row) {
        row.setAttribute('data-checked', e.target.checked ? 'true' : 'false');
        // 快照使用 innerHTML，须同步实际勾选状态和序列化属性。
        e.target.toggleAttribute('checked', e.target.checked);
      }
      notifyChange();
    }
  });

  document.addEventListener('selectionchange', () => {
    if (!isComposing) { rememberSelection(); reportActiveFormat(); }
  });

  let resizeHeightTimer = 0;
  function scheduleResizeHeightReport() {
    if (resizeHeightTimer) clearTimeout(resizeHeightTimer);
    resizeHeightTimer = setTimeout(() => {
      resizeHeightTimer = 0;
      reportHeight();
    }, 60);
  }
  window.addEventListener('resize', reportHeight);
  new ResizeObserver(scheduleResizeHeightReport).observe(wysiwyg);
  new ResizeObserver(scheduleResizeHeightReport).observe(source);

  // ==================== 接收 C# 宿主指令 ====================
  if (window.chrome && window.chrome.webview) {
    window.chrome.webview.addEventListener('message', ev => {
      const msg = ev.data || {};
      switch (msg.type) {
        case 'setTheme': {
          inline = !!msg.inline;
          maxHeight = msg.maxHeight;
          const r = document.documentElement.style;
          if (msg.bg) r.setProperty('--bg', msg.bg);
          if (msg.ink) r.setProperty('--ink', msg.ink);
          if (msg.muted) r.setProperty('--muted', msg.muted);
          if (msg.accent) r.setProperty('--accent', msg.accent);
          if (msg.border) r.setProperty('--border', msg.border);
          if (msg.result) r.setProperty('--result', msg.result);
          if (msg.selected) r.setProperty('--selected', msg.selected);
          if (msg.codeBg) r.setProperty('--code-bg', msg.codeBg);
          if (msg.hlYellow) r.setProperty('--hl-yellow', msg.hlYellow);
          if (msg.hlGreen) r.setProperty('--hl-green', msg.hlGreen);
          if (msg.hlBlue) r.setProperty('--hl-blue', msg.hlBlue);
          if (msg.hlPink) r.setProperty('--hl-pink', msg.hlPink);
          if (msg.hlPurple) r.setProperty('--hl-purple', msg.hlPurple);
          if (msg.fontSize) r.setProperty('--font-size', msg.fontSize + 'px');
          if (msg.minHeight) r.setProperty('--min-h', msg.minHeight + 'px');
          reportHeight();
          break;
        }
        case 'setMarkdown': {
          closeTagPopup();
          documentId = msg.documentId;
          lastHeight = 0;
          lastFormat = '';
          isComposing = false;
          typingEnd = null;
          suppressNotify = true;
          try {
            const md = msg.markdown || '';
            lastReportedMd = md;
            undoStack = [];
            redoStack = [];
            pendingHighlightColor = null;
            if (isSourceMode) {
              renderSourceFromMarkdown(md);
            } else {
              wysiwyg.innerHTML = markdownToWysiwygHtml(md);
            }
            current = snapshot(getMarkdown());
            updateEmptyFlagImmediate();
            reportHeight();
          } finally {
            suppressNotify = false;
          }
          break;
        }
        case 'setMode':
          setMode(!!msg.isSourceMode, false);
          break;
        case 'tagPopupState':
          tagPopupOpen = !!msg.open;
          break;
        case 'insertTag':
          insertSelectedTag(msg.tag || '', !!msg.fromTypedHash);
          break;
        case 'insertImage':
          insertInlineImageAtCaret(msg.src || '');
          break;
        case 'setExpanded':
          document.body.classList.toggle('expanded-mode', !!msg.expanded);
          lastHeight = 0; reportHeight();
          break;
        case 'exec':
          executeCommand(msg.cmd, msg.arg);
          break;
        case 'focus': {
          const ed = activeEditor();
          ed.focus();
          if (msg.toEnd) {
            if (isSourceMode) setSourceCaretPosition(Math.max(0, source.children.length - 1), 99999);
            else placeCaretAtEnd(ed);
            reportHeight();
            revealCaret(true);
          }
          break;
        }
      }
    });
  }

  wysiwyg.innerHTML = '<p><br></p>';
  post({ type: 'ready' });
})();
</script>
</body>
</html>
""";
}
