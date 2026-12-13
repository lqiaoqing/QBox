namespace QBox.Desktop.Notes;

/// <summary>
/// 100% 离线、零外部依赖的速记双视图编辑器前端（HTML + CSS + JS）：
/// - 排版视图（WYSIWYG）：flomo 无符号所见即所得 + Typora 行首/行内快捷触发，原生兼容全部 Windows 中文输入法；
/// - Obsidian 源码视图（Source）：逐行结构化富语法高亮（语法符号淡灰弱化，标题/加粗/斜体/高亮/代码/表格实时排版）且直接可编辑；
/// - 两种视图支持 Ctrl+/ 与工具栏一键无损互切，内置光标处 #标签 联想菜单。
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
  --hl: #FFEC99;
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
  background: transparent;
  padding: 0;
  font-size: inherit;
}
#wysiwyg mark {
  background: var(--hl);
  color: inherit;
  padding: 0 2px;
  border-radius: 3px;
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
#source mark {
  background: var(--hl);
  color: inherit;
  padding: 0 2px;
  border-radius: 3px;
}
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

/* ==================== 内嵌 #标签 联想菜单 ==================== */
#tagMenu {
  position: fixed;
  z-index: 9999;
  min-width: 156px;
  max-width: 230px;
  max-height: 170px;
  overflow-y: auto;
  background: var(--bg);
  border: 1px solid var(--border);
  border-radius: 9px;
  box-shadow: 0 6px 18px rgba(0, 0, 0, 0.14);
  padding: 4px;
}
.tag-header {
  font-size: 11px;
  color: var(--muted);
  padding: 3px 8px 4px 8px;
}
.tag-item {
  display: flex;
  align-items: center;
  justify-content: space-between;
  padding: 5px 8px;
  border-radius: 6px;
  cursor: pointer;
  font-size: 12.5px;
  color: var(--ink);
}
.tag-item:hover, .tag-item.active {
  background: var(--selected);
  color: var(--accent);
}
.tag-count {
  font-size: 11px;
  color: var(--muted);
  margin-left: 8px;
}
</style>
</head>
<body>
<div id="root">
  <div id="wysiwyg" class="editor" contenteditable="true" spellcheck="false" data-empty="true"></div>
  <div id="source" class="editor hidden" contenteditable="true" spellcheck="false" data-empty="true"></div>
  <div id="tagMenu" class="hidden"></div>
</div>
<script>
(function () {
  const wysiwyg = document.getElementById('wysiwyg');
  const source = document.getElementById('source');
  const tagMenu = document.getElementById('tagMenu');

  let isSourceMode = false;
  let isComposing = false;
  let suppressNotify = false;
  let currentTheme = { hl: '#FFEC99' };
  let allTags = [];
  let filteredTags = [];
  let tagActiveIndex = 0;
  let tagOpen = false;
  let tagFromTypedHash = false;
  let lastReportedMd = '';
  let lastHeight = 0;

  function post(msg) {
    if (window.chrome && window.chrome.webview) {
      window.chrome.webview.postMessage(msg);
    }
  }

  function activeEditor() { return isSourceMode ? source : wysiwyg; }

  // ==================== 工具函数 ====================
  function escHtml(s) {
    return (s || '').replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
  }

  function normalizeColor(c) {
    if (!c) return '';
    const m = c.match(/rgba?\((\d+),\s*(\d+),\s*(\d+)(?:,\s*([\d.]+))?\)/i);
    if (m) {
      if (m[4] !== undefined && parseFloat(m[4]) === 0) return 'transparent';
      const hex = '#' + [m[1], m[2], m[3]].map(n => parseInt(n, 10).toString(16).padStart(2, '0')).join('');
      return hex.toUpperCase();
    }
    return c.trim().toUpperCase();
  }

  function isHighlightBg(bg) {
    const n = normalizeColor(bg);
    if (!n || n === 'TRANSPARENT' || n === 'INHERIT' || n === 'INITIAL') return false;
    return n === '#FFEC99' || n === '#634F1D' || n === (currentTheme.hl || '').toUpperCase();
  }

  function countWords(md) {
    if (!md) return 0;
    const stripped = md
      .replace(/```[^\n]*\n?/g, '')
      .replace(/^#{1,3}\s+/gm, '')
      .replace(/^>\s?/gm, '')
      .replace(/^\s*[-*]\s+\[[ xX]\]\s+/gm, '')
      .replace(/^\s*[-*]\s+/gm, '')
      .replace(/^\s*\d+\.\s+/gm, '')
      .replace(/^[-*_]{3,}$/gm, '')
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
      // 行内代码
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
      // 命名链接 [label](url)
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
      // **加粗**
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
      // *斜体*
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
      // ==高亮==
      if (text.startsWith('==', i)) {
        const close = text.indexOf('==', i + 2);
        if (close > i + 2) {
          flushPlain(i);
          out += '<mark>' + renderInlinesHtml(text.slice(i + 2, close)) + '</mark>';
          i = close + 2;
          plainStart = i;
          continue;
        }
      }
      // <u>下划线</u>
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
      // ~~删除线~~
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

      // 围栏代码块
      if (trimmed.startsWith('```')) {
        const lang = trimmed.slice(3).trim();
        const buf = [];
        i++;
        while (i < lines.length && !lines[i].trim().startsWith('```')) {
          buf.push(lines[i]);
          i++;
        }
        if (i < lines.length) i++;
        html.push('<pre class="code-block" data-lang="' + escHtml(lang) + '"><code>' + escHtml(buf.join('\n')) + '</code></pre>');
        continue;
      }

      // 分割线
      if (/^(---|___|\*\*\*)$/.test(trimmed)) {
        html.push('<hr>');
        i++;
        continue;
      }

      // GFM 表格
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

      // 待办
      const todoM = line.match(/^\s*[-*]\s+\[([ xX])\]\s?(.*)$/);
      if (todoM) {
        const checked = todoM[1] !== ' ';
        html.push('<div class="todo-item" data-checked="' + checked + '"><input type="checkbox" contenteditable="false"' + (checked ? ' checked' : '') + '><span class="todo-text">' + (renderInlinesHtml(todoM[2]) || '<br>') + '</span></div>');
        i++;
        continue;
      }

      // 无序列表
      if (/^[-*]\s+/.test(line)) {
        const items = [];
        while (i < lines.length && /^[-*]\s+/.test(lines[i]) && !/^\s*[-*]\s+\[[ xX]\]/.test(lines[i])) {
          items.push('<li>' + (renderInlinesHtml(lines[i].replace(/^[-*]\s+/, '')) || '<br>') + '</li>');
          i++;
        }
        html.push('<ul>' + items.join('') + '</ul>');
        continue;
      }

      // 有序列表
      if (/^\d+\.\s+/.test(line)) {
        const items = [];
        while (i < lines.length && /^\d+\.\s+/.test(lines[i])) {
          items.push('<li>' + (renderInlinesHtml(lines[i].replace(/^\d+\.\s+/, '')) || '<br>') + '</li>');
          i++;
        }
        html.push('<ol>' + items.join('') + '</ol>');
        continue;
      }

      // 标题
      if (line.startsWith('### ')) { html.push('<h3>' + (renderInlinesHtml(line.slice(4)) || '<br>') + '</h3>'); i++; continue; }
      if (line.startsWith('## ')) { html.push('<h2>' + (renderInlinesHtml(line.slice(3)) || '<br>') + '</h2>'); i++; continue; }
      if (line.startsWith('# ')) { html.push('<h1>' + (renderInlinesHtml(line.slice(2)) || '<br>') + '</h1>'); i++; continue; }

      // 引用
      if (line.startsWith('> ') || trimmed === '>') {
        html.push('<blockquote>' + (renderInlinesHtml(line.length > 2 ? line.slice(2) : '') || '<br>') + '</blockquote>');
        i++;
        continue;
      }

      // 普通段落或空行
      html.push('<p>' + (renderInlinesHtml(line) || '<br>') + '</p>');
      i++;
    }

    return html.length ? html.join('') : '<p><br></p>';
  }

  // ==================== WYSIWYG HTML -> Markdown ====================
  function serializeInlineNode(node) {
    if (node.nodeType === Node.TEXT_NODE) return node.nodeValue.replace(/\u200B/g, '');
    if (node.nodeType !== Node.ELEMENT_NODE) return '';
    const tag = node.tagName;
    if (tag === 'BR') return '';
    if (tag === 'INPUT') return '';

    let inner = '';
    for (const child of node.childNodes) inner += serializeInlineNode(child);
    if (!inner) return '';

    if (tag === 'CODE') return '`' + inner + '`';
    if (tag === 'A') {
      const href = node.getAttribute('href') || '';
      if (href && href !== inner) return '[' + inner + '](' + href + ')';
      return inner;
    }

    // 检查组合样式（兼容 Chromium execCommand 生成的 b/strong/i/em/u/strike/del/mark/span）
    const style = node.style || {};
    const bold = tag === 'B' || tag === 'STRONG' || style.fontWeight === 'bold' || parseInt(style.fontWeight, 10) >= 600;
    const italic = tag === 'I' || tag === 'EM' || style.fontStyle === 'italic';
    const under = tag === 'U' || (style.textDecoration || '').includes('underline') || (style.textDecorationLine || '').includes('underline');
    const strike = tag === 'S' || tag === 'STRIKE' || tag === 'DEL' || (style.textDecoration || '').includes('line-through') || (style.textDecorationLine || '').includes('line-through');
    const hl = tag === 'MARK' || isHighlightBg(style.backgroundColor);

    let res = inner;
    if (hl) res = '==' + res + '==';
    if (under) res = '<u>' + res + '</u>';
    if (strike) res = '~~' + res + '~~';
    if (italic) res = '*' + res + '*';
    if (bold) res = '**' + res + '**';
    return res;
  }

  function serializeChildrenInlines(el) {
    let s = '';
    for (const c of el.childNodes) s += serializeInlineNode(c);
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

      if (tag === 'H1') { lines.push('# ' + serializeChildrenInlines(node)); continue; }
      if (tag === 'H2') { lines.push('## ' + serializeChildrenInlines(node)); continue; }
      if (tag === 'H3') { lines.push('### ' + serializeChildrenInlines(node)); continue; }
      if (tag === 'BLOCKQUOTE') { lines.push('> ' + serializeChildrenInlines(node)); continue; }
      if (tag === 'HR') { lines.push('---'); continue; }
      if (tag === 'PRE') {
        const lang = node.getAttribute('data-lang') || '';
        const code = (node.innerText || '').replace(/\r\n/g, '\n').replace(/\n$/, '');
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
        const txt = node.querySelector('.todo-text');
        const mark = (cb && cb.checked) ? 'x' : ' ';
        lines.push('- [' + mark + '] ' + (txt ? serializeChildrenInlines(txt) : ''));
        continue;
      }
      lines.push(serializeChildrenInlines(node));
    }

    while (lines.length > 0 && lines[lines.length - 1] === '') lines.pop();
    return lines.join('\n');
  }

  // ==================== Obsidian 源码视图渲染与光标保持 ====================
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
          out += '<span class="md-sym">==</span><mark>' + highlightSourceInline(text.slice(i + 2, close)) + '</mark><span class="md-sym">==</span>';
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

  function sourceToMarkdown() {
    const lines = [];
    for (const child of source.childNodes) {
      if (child.nodeType === Node.TEXT_NODE) {
        lines.push(child.nodeValue.replace(/\u200B/g, ''));
      } else if (child.nodeType === Node.ELEMENT_NODE) {
        lines.push((child.textContent || '').replace(/\u200B/g, ''));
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

  function refreshSourceHighlightPreservingCaret() {
    const pos = getSourceCaretPosition();
    const md = sourceToMarkdown();
    renderSourceFromMarkdown(md);
    setSourceCaretPosition(pos.line, pos.offset);
  }

  // ==================== 统一状态同步与高度回报 ====================
  function getMarkdown() {
    return isSourceMode ? sourceToMarkdown() : wysiwygToMarkdown();
  }

  function updateEmptyFlag() {
    const md = getMarkdown();
    const empty = md.trim().length === 0;
    wysiwyg.setAttribute('data-empty', empty ? 'true' : 'false');
    source.setAttribute('data-empty', empty ? 'true' : 'false');
    return md;
  }

  function reportHeight() {
    const ed = activeEditor();
    const h = Math.ceil(ed.scrollHeight) + 2;
    if (h !== lastHeight) {
      lastHeight = h;
      post({ type: 'height', height: h });
    }
  }

  function notifyChange() {
    if (suppressNotify) return;
    const md = updateEmptyFlag();
    reportHeight();
    if (md !== lastReportedMd) {
      lastReportedMd = md;
      post({ type: 'changed', markdown: md, wordCount: countWords(md) });
    }
    reportActiveFormat();
  }

  function reportActiveFormat() {
    if (isSourceMode) {
      post({ type: 'format', bold: false, italic: false, underline: false, strike: false, highlight: false, heading: 0 });
      return;
    }
    let bold = false, italic = false, underline = false, strike = false, highlight = false, heading = 0;
    try {
      bold = document.queryCommandState('bold');
      italic = document.queryCommandState('italic');
      underline = document.queryCommandState('underline');
      strike = document.queryCommandState('strikeThrough');
      const bg = document.queryCommandValue('hiliteColor') || document.queryCommandValue('backColor');
      highlight = isHighlightBg(bg);
      const sel = window.getSelection();
      if (sel && sel.rangeCount > 0) {
        let cur = sel.anchorNode;
        while (cur && cur !== wysiwyg) {
          if (cur.nodeType === Node.ELEMENT_NODE) {
            if (cur.tagName === 'MARK' || isHighlightBg(cur.style && cur.style.backgroundColor)) highlight = true;
            if (cur.tagName === 'H1') heading = 1;
            else if (cur.tagName === 'H2') heading = 2;
            else if (cur.tagName === 'H3') heading = 3;
          }
          cur = cur.parentNode;
        }
      }
    } catch (_) {}
    post({ type: 'format', bold, italic, underline, strike, highlight, heading });
  }

  // ==================== 视图切换 ====================
  function setMode(sourceMode, notify = true) {
    const next = !!sourceMode;
    if (next === isSourceMode) return;
    const md = getMarkdown();
    suppressNotify = true;
    try {
      isSourceMode = next;
      closeTagMenu();
      if (isSourceMode) {
        wysiwyg.classList.add('hidden');
        source.classList.remove('hidden');
        renderSourceFromMarkdown(md);
        source.focus();
        setSourceCaretPosition(Math.max(0, source.children.length - 1), 99999);
      } else {
        source.classList.add('hidden');
        wysiwyg.classList.remove('hidden');
        wysiwyg.innerHTML = markdownToWysiwygHtml(md);
        wysiwyg.focus();
        placeCaretAtEnd(wysiwyg);
      }
      updateEmptyFlag();
      reportHeight();
    } finally {
      suppressNotify = false;
    }
    reportActiveFormat();
    if (notify) post({ type: 'mode', isSourceMode });
  }

  function placeCaretAtEnd(el) {
    const sel = window.getSelection();
    const range = document.createRange();
    range.selectNodeContents(el);
    range.collapse(false);
    sel.removeAllRanges();
    sel.addRange(range);
  }

  // ==================== 排版视图块级辅助与 Typora 触发 ====================
  function findCurrentBlock() {
    const sel = window.getSelection();
    if (!sel || sel.rangeCount === 0) return null;
    let node = sel.anchorNode;
    while (node && node.parentNode !== wysiwyg) node = node.parentNode;
    return node && node.nodeType === Node.ELEMENT_NODE ? node : null;
  }

  function convertBlockTag(block, newTag) {
    if (!block) return;
    const el = document.createElement(newTag);
    el.innerHTML = block.innerHTML || '<br>';
    wysiwyg.replaceChild(el, block);
    placeCaretAtEnd(el);
  }

  function toggleTodoInWysiwyg() {
    const block = findCurrentBlock();
    if (block && block.classList.contains('todo-item')) {
      const txt = block.querySelector('.todo-text');
      const p = document.createElement('p');
      p.innerHTML = (txt && txt.innerHTML) ? txt.innerHTML : '<br>';
      wysiwyg.replaceChild(p, block);
      placeCaretAtEnd(p);
      return;
    }
    const html = block ? block.innerHTML : '<br>';
    const div = document.createElement('div');
    div.className = 'todo-item';
    div.setAttribute('data-checked', 'false');
    div.innerHTML = '<input type="checkbox" contenteditable="false"><span class="todo-text">' + (html || '<br>') + '</span>';
    if (block) wysiwyg.replaceChild(div, block);
    else wysiwyg.appendChild(div);
    placeCaretAtEnd(div.querySelector('.todo-text'));
  }

  function toggleQuoteInWysiwyg() {
    const block = findCurrentBlock();
    if (block && block.tagName === 'BLOCKQUOTE') {
      convertBlockTag(block, 'p');
    } else if (block) {
      convertBlockTag(block, 'blockquote');
    } else {
      const bq = document.createElement('blockquote');
      bq.innerHTML = '<br>';
      wysiwyg.appendChild(bq);
      placeCaretAtEnd(bq);
    }
  }

  function insertCodeBlockInWysiwyg(lang = '') {
    const pre = document.createElement('pre');
    pre.className = 'code-block';
    pre.setAttribute('data-lang', lang);
    const code = document.createElement('code');
    code.innerHTML = '<br>';
    pre.appendChild(code);
    const after = document.createElement('p');
    after.innerHTML = '<br>';
    const block = findCurrentBlock();
    if (block) {
      if ((block.textContent || '').trim() === '') {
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
    r.setStart(code, 0);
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
    const before = pre.toString();

    let matched = false;
    let action = null;
    if (before === '#') { matched = true; action = () => convertBlockTag(block, 'h1'); }
    else if (before === '##') { matched = true; action = () => convertBlockTag(block, 'h2'); }
    else if (before === '###') { matched = true; action = () => convertBlockTag(block, 'h3'); }
    else if (before === '>') { matched = true; action = () => convertBlockTag(block, 'blockquote'); }
    else if (before === '-' || before === '*') { matched = true; action = () => document.execCommand('insertUnorderedList'); }
    else if (before === '1.') { matched = true; action = () => document.execCommand('insertOrderedList'); }
    else if (before === '[]' || before === '[ ]') { matched = true; action = () => toggleTodoInWysiwyg(); }

    if (!matched) return false;
    e.preventDefault();
    pre.deleteContents();
    if (block.innerHTML === '') block.innerHTML = '<br>';
    action();
    notifyChange();
    return true;
  }

  function tryTyporaInlineTrigger() {
    if (isComposing || isSourceMode) return;
    const sel = window.getSelection();
    if (!sel || !sel.isCollapsed || sel.rangeCount === 0) return;
    const node = sel.anchorNode;
    if (!node || node.nodeType !== Node.TEXT_NODE) return;
    if (node.parentElement && node.parentElement.closest('pre.code-block, code')) return;

    const text = node.nodeValue;
    const offset = sel.anchorOffset;
    const before = text.slice(0, offset);

    const patterns = [
      { re: /\*\*([^*\n]+)\*\*$/, tag: 'strong' },
      { re: /==([^=\n]+)==$/, tag: 'mark' },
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
      const inner = m[1];
      const prefix = text.slice(0, startIdx);
      const suffix = text.slice(offset);

      const parent = node.parentNode;
      const el = document.createElement(p.tag);
      el.textContent = inner;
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

  // ==================== 统一命令入口（工具栏 + 快捷键） ====================
  function execCommandInSource(cmd, arg) {
    source.focus();
    const sel = window.getSelection();
    if (!sel || sel.rangeCount === 0) setSourceCaretPosition(0, 0);
    const pos = getSourceCaretPosition();
    const selectedText = sel.toString();

    function wrapSelection(open, close) {
      if (selectedText) {
        document.execCommand('insertText', false, open + selectedText + close);
      } else {
        document.execCommand('insertText', false, open + close);
        const after = getSourceCaretPosition();
        refreshSourceHighlightPreservingCaret();
        setSourceCaretPosition(after.line, Math.max(0, after.offset - close.length));
        notifyChange();
        return;
      }
      refreshSourceHighlightPreservingCaret();
      notifyChange();
    }

    function toggleLinePrefix(prefix, cycleHeadings = false) {
      const lines = sourceToMarkdown().split('\n');
      const idx = Math.max(0, Math.min(pos.line, lines.length - 1));
      let cur = lines[idx] || '';
      let delta = 0;
      if (cycleHeadings) {
        if (cur.startsWith('### ')) { cur = cur.slice(4); delta = -4; }
        else if (cur.startsWith('## ')) { cur = '### ' + cur.slice(3); delta = 1; }
        else if (cur.startsWith('# ')) { cur = '## ' + cur.slice(2); delta = 1; }
        else { cur = '# ' + cur; delta = 2; }
      } else if (cur.startsWith(prefix)) {
        cur = cur.slice(prefix.length);
        delta = -prefix.length;
      } else {
        cur = prefix + cur;
        delta = prefix.length;
      }
      lines[idx] = cur;
      renderSourceFromMarkdown(lines.join('\n'));
      setSourceCaretPosition(idx, Math.max(0, pos.offset + delta));
      notifyChange();
    }

    switch (cmd) {
      case 'bold': wrapSelection('**', '**'); break;
      case 'italic': wrapSelection('*', '*'); break;
      case 'underline': wrapSelection('<u>', '</u>'); break;
      case 'strike': wrapSelection('~~', '~~'); break;
      case 'highlight': wrapSelection('==', '=='); break;
      case 'inlineCode': wrapSelection('`', '`'); break;
      case 'heading': toggleLinePrefix('', true); break;
      case 'bullet': toggleLinePrefix('- '); break;
      case 'ordered': toggleLinePrefix('1. '); break;
      case 'todo': toggleLinePrefix('- [ ] '); break;
      case 'quote': toggleLinePrefix('> '); break;
      case 'codeblock':
        document.execCommand('insertText', false, '\n```\n\n```\n');
        refreshSourceHighlightPreservingCaret();
        notifyChange();
        break;
      case 'tag':
        openTagMenu(false);
        break;
      case 'toggleMode':
        setMode(!isSourceMode);
        break;
    }
  }

  function executeCommand(cmd, arg) {
    if (cmd === 'toggleMode') { setMode(!isSourceMode); return; }
    if (isSourceMode) { execCommandInSource(cmd, arg); return; }

    wysiwyg.focus();
    switch (cmd) {
      case 'bold': document.execCommand('bold'); break;
      case 'italic': document.execCommand('italic'); break;
      case 'underline': document.execCommand('underline'); break;
      case 'strike': document.execCommand('strikeThrough'); break;
      case 'highlight': {
        const bg = document.queryCommandValue('hiliteColor') || document.queryCommandValue('backColor');
        const active = isHighlightBg(bg);
        document.execCommand('hiliteColor', false, active ? 'transparent' : (currentTheme.hl || '#FFEC99'));
        break;
      }
      case 'inlineCode': {
        const sel = window.getSelection();
        if (sel && !sel.isCollapsed) {
          document.execCommand('insertHTML', false, '<code>' + escHtml(sel.toString()) + '</code>');
        }
        break;
      }
      case 'heading': {
        const block = findCurrentBlock();
        if (!block) break;
        if (block.tagName === 'H1') convertBlockTag(block, 'h2');
        else if (block.tagName === 'H2') convertBlockTag(block, 'h3');
        else if (block.tagName === 'H3') convertBlockTag(block, 'p');
        else convertBlockTag(block, 'h1');
        break;
      }
      case 'bullet': document.execCommand('insertUnorderedList'); break;
      case 'ordered': document.execCommand('insertOrderedList'); break;
      case 'todo': toggleTodoInWysiwyg(); break;
      case 'quote': toggleQuoteInWysiwyg(); break;
      case 'codeblock': insertCodeBlockInWysiwyg(); break;
      case 'tag': openTagMenu(false); return;
    }
    notifyChange();
  }

  // ==================== 光标处 #标签 联想菜单 ====================
  function openTagMenu(fromTypedHash, filterText = '') {
    tagFromTypedHash = fromTypedHash;
    const q = (filterText || '').toLowerCase();
    filteredTags = allTags.filter(t => !q || t.tag.toLowerCase().includes(q)).slice(0, 12);
    if (filteredTags.length === 0) {
      if (fromTypedHash) { closeTagMenu(); return; }
    }
    tagActiveIndex = 0;
    renderTagMenu();
    positionTagMenu();
    tagMenu.classList.remove('hidden');
    tagOpen = true;
  }

  function closeTagMenu() {
    tagOpen = false;
    tagMenu.classList.add('hidden');
  }

  function renderTagMenu() {
    if (filteredTags.length === 0) {
      tagMenu.innerHTML = '<div class="tag-header">暂无已有标签，直接输入 #名称 即可创建</div>';
      return;
    }
    let html = '<div class="tag-header">选择已有标签</div>';
    filteredTags.forEach((item, idx) => {
      html += '<div class="tag-item' + (idx === tagActiveIndex ? ' active' : '') + '" data-idx="' + idx + '">'
            + '<span>#' + escHtml(item.tag) + '</span>'
            + '<span class="tag-count">' + item.count + '</span>'
            + '</div>';
    });
    tagMenu.innerHTML = html;
    tagMenu.querySelectorAll('.tag-item').forEach(el => {
      el.addEventListener('mousedown', ev => {
        ev.preventDefault();
        const idx = parseInt(el.getAttribute('data-idx'), 10);
        if (filteredTags[idx]) insertSelectedTag(filteredTags[idx].tag);
      });
    });
  }

  function positionTagMenu() {
    const sel = window.getSelection();
    let x = 8, y = 26;
    if (sel && sel.rangeCount > 0) {
      const rect = sel.getRangeAt(0).getBoundingClientRect();
      if (rect && (rect.width > 0 || rect.height > 0)) {
        x = rect.left;
        y = rect.bottom + 4;
      }
    }
    const maxW = Math.max(20, window.innerWidth - 190);
    tagMenu.style.left = Math.max(4, Math.min(x, maxW)) + 'px';
    const menuH = Math.min(170, Math.max(60, filteredTags.length * 28 + 30));
    if (y + menuH > window.innerHeight && y - menuH - 24 > 4) {
      tagMenu.style.top = (y - menuH - 22) + 'px';
    } else {
      tagMenu.style.top = Math.max(4, y) + 'px';
    }
  }

  function insertSelectedTag(tagName) {
    closeTagMenu();
    const ed = activeEditor();
    ed.focus();
    const sel = window.getSelection();
    if (tagFromTypedHash && sel && sel.isCollapsed && sel.rangeCount > 0) {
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

  // ==================== 事件绑定 ====================
  function onKeyDown(e) {
    if (tagOpen) {
      if (e.key === 'ArrowDown') {
        e.preventDefault();
        if (filteredTags.length) { tagActiveIndex = (tagActiveIndex + 1) % filteredTags.length; renderTagMenu(); }
        return;
      }
      if (e.key === 'ArrowUp') {
        e.preventDefault();
        if (filteredTags.length) { tagActiveIndex = (tagActiveIndex - 1 + filteredTags.length) % filteredTags.length; renderTagMenu(); }
        return;
      }
      if (e.key === 'Enter') {
        if (filteredTags[tagActiveIndex]) {
          e.preventDefault();
          insertSelectedTag(filteredTags[tagActiveIndex].tag);
          return;
        }
        closeTagMenu();
      }
      if (e.key === 'Escape') {
        e.preventDefault();
        closeTagMenu();
        return;
      }
    }

    if (e.ctrlKey && !e.altKey) {
      const k = e.key.toLowerCase();
      if (e.key === 'Enter') { e.preventDefault(); post({ type: 'submit' }); return; }
      if (e.key === '/' || e.code === 'Slash') { e.preventDefault(); setMode(!isSourceMode); return; }
      if (k === 'b') { e.preventDefault(); executeCommand('bold'); return; }
      if (k === 'i') { e.preventDefault(); executeCommand('italic'); return; }
      if (k === 'u') { e.preventDefault(); executeCommand('underline'); return; }
      if (k === 'e') { e.preventDefault(); executeCommand('inlineCode'); return; }
      if (e.shiftKey && k === 'h') { e.preventDefault(); executeCommand('highlight'); return; }
      if (e.shiftKey && k === 'x') { e.preventDefault(); executeCommand('strike'); return; }
    }

    if (e.key === 'Escape') {
      e.preventDefault();
      post({ type: 'escape' });
      return;
    }

    if (!isSourceMode && !isComposing) {
      if (e.key === ' ' && tryTyporaBlockTriggerOnSpace(e)) return;

      // WYSIWYG 特殊回车处理：代码块 / 待办 / 分割线 / 引用退出
      if (e.key === 'Enter' && !e.shiftKey) {
        const block = findCurrentBlock();
        if (block) {
          const text = (block.textContent || '').trim();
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
            const codeEl = block.querySelector('code') || block;
            const raw = codeEl.textContent || '';
            if (raw.endsWith('\n') || raw.trim() === '') {
              e.preventDefault();
              if (raw.endsWith('\n')) codeEl.textContent = raw.slice(0, -1);
              const p = document.createElement('p');
              p.innerHTML = '<br>';
              block.after(p);
              placeCaretAtEnd(p);
              notifyChange();
              return;
            }
            e.preventDefault();
            document.execCommand('insertText', false, '\n');
            notifyChange();
            return;
          }
          if (block.classList.contains('todo-item')) {
            e.preventDefault();
            const txtEl = block.querySelector('.todo-text');
            if (!txtEl || (txtEl.textContent || '').trim() === '') {
              const p = document.createElement('p');
              p.innerHTML = '<br>';
              wysiwyg.replaceChild(p, block);
              placeCaretAtEnd(p);
            } else {
              const next = document.createElement('div');
              next.className = 'todo-item';
              next.setAttribute('data-checked', 'false');
              next.innerHTML = '<input type="checkbox" contenteditable="false"><span class="todo-text"><br></span>';
              block.after(next);
              placeCaretAtEnd(next.querySelector('.todo-text'));
            }
            notifyChange();
            return;
          }
          if (block.tagName === 'BLOCKQUOTE' && text === '') {
            e.preventDefault();
            convertBlockTag(block, 'p');
            notifyChange();
            return;
          }
        }
      }

      if (e.key === 'Backspace') {
        const block = findCurrentBlock();
        if (block && block.classList.contains('todo-item')) {
          const txtEl = block.querySelector('.todo-text');
          const sel = window.getSelection();
          if (txtEl && sel && sel.isCollapsed && sel.anchorOffset === 0) {
            const pre = document.createRange();
            pre.selectNodeContents(txtEl);
            pre.setEnd(sel.anchorNode, sel.anchorOffset);
            if (pre.toString().length === 0) {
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

    // 源码视图回车：续接列表/待办/引用或拆分新行
    if (isSourceMode && !isComposing && e.key === 'Enter' && !e.shiftKey) {
      e.preventDefault();
      const pos = getSourceCaretPosition();
      const lines = sourceToMarkdown().split('\n');
      const idx = Math.max(0, Math.min(pos.line, lines.length - 1));
      const cur = lines[idx] || '';
      const head = cur.slice(0, pos.offset);
      const tail = cur.slice(pos.offset);

      const todoEmpty = head.match(/^\s*[-*]\s+\[[ xX]\]\s*$/) && tail.trim() === '';
      const listEmpty = head.match(/^\s*(?:[-*]|\d+\.)\s*$/) && tail.trim() === '';
      const quoteEmpty = head.match(/^\s*>\s*$/) && tail.trim() === '';
      if (todoEmpty || listEmpty || quoteEmpty) {
        lines[idx] = '';
        renderSourceFromMarkdown(lines.join('\n'));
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

      lines[idx] = head;
      lines.splice(idx + 1, 0, nextPrefix + tail);
      renderSourceFromMarkdown(lines.join('\n'));
      setSourceCaretPosition(idx + 1, nextPrefix.length);
      notifyChange();
      return;
    }
  }

  function handlePaste(e) {
    const dt = e.clipboardData;
    if (!dt) return;
    if (dt.items) {
      for (const item of dt.items) {
        if (item.type && item.type.startsWith('image/')) {
          e.preventDefault();
          post({ type: 'pasteImage' });
          return;
        }
      }
    }
    e.preventDefault();
    const text = dt.getData('text/plain') || '';
    if (!text) return;
    if (isSourceMode) {
      const pos = getSourceCaretPosition();
      const lines = sourceToMarkdown().split('\n');
      const idx = Math.max(0, Math.min(pos.line, lines.length - 1));
      const cur = lines[idx] || '';
      const pasteLines = text.replace(/\r\n/g, '\n').replace(/\r/g, '\n').split('\n');
      const head = cur.slice(0, pos.offset);
      const tail = cur.slice(pos.offset);
      if (pasteLines.length === 1) {
        lines[idx] = head + pasteLines[0] + tail;
        renderSourceFromMarkdown(lines.join('\n'));
        setSourceCaretPosition(idx, head.length + pasteLines[0].length);
      } else {
        const first = head + pasteLines[0];
        const last = pasteLines[pasteLines.length - 1] + tail;
        const mid = pasteLines.slice(1, -1);
        lines.splice(idx, 1, first, ...mid, last);
        renderSourceFromMarkdown(lines.join('\n'));
        setSourceCaretPosition(idx + pasteLines.length - 1, pasteLines[pasteLines.length - 1].length);
      }
      notifyChange();
    } else {
      document.execCommand('insertText', false, text);
      notifyChange();
    }
  }

  function checkTagTriggerAfterInput() {
    const sel = window.getSelection();
    if (!sel || !sel.isCollapsed || sel.rangeCount === 0) { closeTagMenu(); return; }
    const node = sel.anchorNode;
    if (!node || node.nodeType !== Node.TEXT_NODE) { closeTagMenu(); return; }
    const before = node.nodeValue.slice(0, sel.anchorOffset);
    const m = before.match(/(?:^|[\s\u00A0(（【])#([\p{L}\p{N}_/\-]*)$/u);
    if (m) {
      // 行首单独输入 # 准备打标题时不抢着弹空标签列表（已有标签才弹，按空格自动转标题并关闭）
      openTagMenu(true, m[1]);
    } else if (tagOpen) {
      closeTagMenu();
    }
  }

  [wysiwyg, source].forEach(ed => {
    ed.addEventListener('compositionstart', () => { isComposing = true; });
    ed.addEventListener('compositionend', () => {
      isComposing = false;
      if (isSourceMode) refreshSourceHighlightPreservingCaret();
      else tryTyporaInlineTrigger();
      checkTagTriggerAfterInput();
      notifyChange();
    });
    ed.addEventListener('keydown', onKeyDown);
    ed.addEventListener('paste', handlePaste);
    ed.addEventListener('input', () => {
      if (isComposing) {
        reportHeight();
        return;
      }
      if (isSourceMode) {
        refreshSourceHighlightPreservingCaret();
      } else {
        tryTyporaInlineTrigger();
      }
      checkTagTriggerAfterInput();
      notifyChange();
    });
    ed.addEventListener('focus', () => post({ type: 'focus', focused: true }));
    ed.addEventListener('blur', () => {
      setTimeout(() => { if (!tagMenu.matches(':hover')) closeTagMenu(); }, 120);
      post({ type: 'focus', focused: false });
    });
  });

  // 待办勾选同步
  wysiwyg.addEventListener('change', e => {
    if (e.target && e.target.type === 'checkbox') {
      const row = e.target.closest('.todo-item');
      if (row) row.setAttribute('data-checked', e.target.checked ? 'true' : 'false');
      notifyChange();
    }
  });

  document.addEventListener('selectionchange', () => {
    if (!isComposing) reportActiveFormat();
  });

  new ResizeObserver(reportHeight).observe(wysiwyg);
  new ResizeObserver(reportHeight).observe(source);

  // ==================== 接收 C# 宿主指令 ====================
  if (window.chrome && window.chrome.webview) {
    window.chrome.webview.addEventListener('message', ev => {
      const msg = ev.data || {};
      switch (msg.type) {
        case 'setTheme': {
          currentTheme = msg;
          const r = document.documentElement.style;
          if (msg.bg) r.setProperty('--bg', msg.bg);
          if (msg.ink) r.setProperty('--ink', msg.ink);
          if (msg.muted) r.setProperty('--muted', msg.muted);
          if (msg.accent) r.setProperty('--accent', msg.accent);
          if (msg.border) r.setProperty('--border', msg.border);
          if (msg.result) r.setProperty('--result', msg.result);
          if (msg.selected) r.setProperty('--selected', msg.selected);
          if (msg.hl) r.setProperty('--hl', msg.hl);
          if (msg.codeBg) r.setProperty('--code-bg', msg.codeBg);
          if (msg.fontSize) r.setProperty('--font-size', msg.fontSize + 'px');
          if (msg.minHeight) r.setProperty('--min-h', msg.minHeight + 'px');
          reportHeight();
          break;
        }
        case 'setMarkdown': {
          suppressNotify = true;
          try {
            const md = msg.markdown || '';
            lastReportedMd = md;
            if (isSourceMode) {
              renderSourceFromMarkdown(md);
            } else {
              wysiwyg.innerHTML = markdownToWysiwygHtml(md);
            }
            updateEmptyFlag();
            reportHeight();
          } finally {
            suppressNotify = false;
          }
          break;
        }
        case 'setMode':
          setMode(!!msg.isSourceMode, false);
          break;
        case 'setTags':
          allTags = Array.isArray(msg.tags) ? msg.tags : [];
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
