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
#wysiwyg ul.tasks { list-style:none; padding-left:20px }
#wysiwyg .todo-item { position:relative }
#wysiwyg .todo-item > input {
  position:absolute; left:-20px; top:0.5lh; transform:translateY(-50%);
  font:inherit; width:13px; height:13px; margin:0; accent-color:var(--accent); cursor:pointer;
}
#wysiwyg .todo-item[data-checked="true"] > .todo-text { text-decoration:line-through; color:var(--muted) }
#wysiwyg li > .list-text { min-width: 3px }
#wysiwyg .grid-block { overflow-x:auto; margin:4px 0; padding:20px; width:fit-content; max-width:100%; cursor:text }
#wysiwyg .grid-block .range-cell {
  background:var(--selected); caret-color:transparent;
  box-shadow:inset 0 var(--rt,0px) var(--accent),inset 0 var(--rb,0px) var(--accent),
             inset var(--rl,0px) 0 var(--accent),inset var(--rr,0px) 0 var(--accent);
}
#wysiwyg .range-cell::selection { background:transparent }
#wysiwyg td.active-cell,#wysiwyg th.active-cell { box-shadow:inset 0 0 0 1.5px var(--accent); }
#table-tools button { font:12px "Microsoft YaHei UI"; color:var(--ink); border:0; border-radius:5px; background:transparent; cursor:pointer }
#table-tools .grid-handle { position:fixed; z-index:9; padding:0; width:18px; height:18px; background:var(--result); color:var(--accent); touch-action:none; }
#table-tools.grid-menu { position:fixed; z-index:10; display:grid; grid-template-columns:repeat(2,1fr); background:var(--bg); border:1px solid var(--border); border-radius:8px; padding:5px; overflow-y:auto; box-shadow:0 3px 12px #0002 }
#table-tools.grid-menu button { text-align:left; padding:5px 10px; white-space:nowrap }
#table-tools.grid-menu button:disabled { opacity:.38; cursor:default }
#table-tools button:enabled:hover { color:var(--accent); background:var(--selected) }
#wysiwyg table {
  border-collapse: collapse;
  width: auto;
  max-width: 100%;
  overflow-wrap:anywhere;
  margin: 0;
  font-size: 12.5px;
}
#wysiwyg th, #wysiwyg td {
  border: 1px solid var(--border);
  padding: 4px 8px;
  text-align: left;
  min-width: 80px;
  height: 32px;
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
  cursor: zoom-in;
}
#wysiwyg .inline-img-block[data-width] img { width:100%; height:auto; max-height:none }
#wysiwyg .inline-img-block:is(:hover,.img-selected) { overflow:visible; z-index:2 }
#wysiwyg .img-tools { display:none; position:absolute; left:4px; top:4px; max-width:calc(100% - 32px); flex-wrap:wrap; background:#191919ce; border-radius:6px }
#wysiwyg .inline-img-block:is(:hover,.img-selected) .img-tools { display:flex; max-width:none; width:max-content; white-space:nowrap }
#wysiwyg .inline-img-block.img-small .img-tools { top:100%; left:0; z-index:2 }
#wysiwyg .img-tools button { padding:3px 6px; font-size:12px; background:transparent; border:0; color:white; cursor:pointer }
#wysiwyg .img-tools button::before { content:attr(data-label) }
#wysiwyg .img-tools button:hover { background:var(--accent); border-radius:5px }
#wysiwyg .img-grip { display:none; position:absolute; right:0; bottom:0; width:18px; height:18px; cursor:nwse-resize; touch-action:none;
  background:linear-gradient(135deg, transparent 40%, white 40% 50%,var(--accent) 50% 65%,white 65% 75%,var(--accent) 75%) }
#wysiwyg .inline-img-block:is(:hover,.img-selected) .img-grip { display:block }
#wysiwyg .img-selected { outline:2px solid var(--accent); outline-offset:1px }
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

  // 与 C# 回读规则一致：仅未转义的管道符分列，空列和原始反斜杠保留。
  function splitTableRow(line, positions = false) {
    const raw = line.trim();
    if (!raw.includes('|')) return null;
    const outer = raw.startsWith('|'), parts = [];
    let cell = '', closed = false, start = outer ? 1 : 0;
    function push() {
      parts.push(positions ? line.indexOf(raw)+start+cell.length-cell.trimStart().length : cell.trim());
      cell = '';
    }
    for (let i=start; i<raw.length; i++) {
      if (raw[i] === '\\' && ['\\','|'].includes(raw[i+1])) cell += raw[++i];
      else if (raw[i] === '|') {
        push();
        closed = i === raw.length-1;
        start = i+1;
      } else cell += raw[i];
    }
    if (!closed) push();
    return parts.length >= 2 || (outer && closed && parts.length===1) ? parts : null;
  }

  function isTableSep(line, cols) {
    const cells = splitTableRow(line);
    return cells && cells.length===cols && cells.every(c => /^:?-{2,}:?$/.test(c));
  }

  function tableElement(rows, separators = [], markdown = false) {
    const wrap = document.createElement('section');
    wrap.className = 'grid-block';
    const table = document.createElement('table');
    wrap.append(table);
    const head = table.createTHead(), body = table.createTBody();
    const cols = rows.reduce((n,row)=>Math.max(n,row.length),0);
    rows.forEach((row,r) => {
      const tr = (r ? body : head).insertRow();
      for (let c=0; c<cols; c++) {
        const cell = document.createElement(r ? 'td' : 'th');
        const sep = separators[c] || '';
        cell.style.textAlign = sep.endsWith(':') ? (sep.startsWith(':')?'center':'right') : sep.startsWith(':')?'left':'';
        const text = row[c] || '';
        cell.innerHTML = (markdown ? renderInlinesHtml(text) : escHtml(text)) || '<br>';
        tr.append(cell);
      }
    });
    return wrap;
  }

  function serializeTable(table) {
    const lines = [];
    for (const tr of table.rows) {
      const values = Array.from(tr.cells, cell => serializeChildrenInlines(cell)
        .replace(/\n/g,' ').replace(/[\\|]/g, '\\$&'));
      lines.push('| ' + values.join(' | ') + ' |');
      if (!tr.rowIndex) lines.push('| ' + Array.from(tr.cells, cell =>
        ({left:':---',center:':---:',right:'---:'}[cell.style.textAlign] || '---')).join(' | ') + ' |');
    }
    return lines;
  }

  function currentCell() {
    const node = getSelection().focusNode;
    const cell = (node?.nodeType===1 ? node : node?.parentElement)?.closest('th,td');
    return cell && wysiwyg.contains(cell) ? cell : null;
  }

  function focusCell(cell, end=false) {
    if (!cell) return;
    wysiwyg.focus({preventScroll:true});
    const p = textPoint(cell,end ? cell.textContent.length : 0);
    getSelection().setBaseAndExtent(...p,...p);
    cell.scrollIntoView({block:'nearest', inline:'nearest'});
    revealCaret();
  }

  function afterBlock(block) {
    let next = block.nextElementSibling;
    if (!next?.matches('p')) { next=makeRow('p',''); block.after(next); }
    caret(rowsOf(wysiwyg).indexOf(next),0);
    revealCaret();
  }

  function outsideTable(wrap,before=false) {
    wysiwyg.focus({preventScroll:true});
    if (!before) { afterBlock(wrap); return; }
    let p=wrap.previousElementSibling;
    if (!p?.matches('p')) { p=makeRow('p',''); wrap.before(p); }
    caret(rowsOf(wysiwyg).indexOf(p),p.textContent.length);
    revealCaret();
  }

  // 仅单元格接受文字。浏览器也可能用方向键把光标放在 section 或 tbody 上。
  function escapeShell() {
    const sel=getSelection();
    if (isSourceMode || !sel.isCollapsed || currentCell()) return false;
    const wrap=findCurrentBlock();
    if (!wrap?.matches('.grid-block')) return false;
    outsideTable(wrap,sel.anchorNode===wrap && sel.anchorOffset===0);
    return true;
  }

  const cellAt=node=>(node?.nodeType===1 ? node : node?.parentElement)?.closest('#wysiwyg td,#wysiwyg th');
  let gridRange=null, rangeStart=null;
  function clearRange() {
    if (!gridRange) return;
    for (const row of gridRange.cells) for (const c of row) {
      c.classList.remove('range-cell');
      for (const key of ['--rt','--rb','--rl','--rr']) c.style.removeProperty(key);
    }
    gridRange=null;
  }

  // 选区和浏览器的文字选区独立，原生连续选区会包含矩形外的整行文字。
  function selectCells(anchor,head) {
    const table=anchor.closest('table');
    if (!table || table!==head?.closest('table')) return;
    if (gridRange?.anchor===anchor && gridRange.head===head) return;
    clearRange();
    const [top,bottom]=[anchor.parentElement.rowIndex,head.parentElement.rowIndex].sort((a,b)=>a-b);
    const [left,right]=[anchor.cellIndex,head.cellIndex].sort((a,b)=>a-b);
    const cells=[];
    for(let r=top;r<=bottom;r++) {
      const line=[];
      for(let c=left;c<=right;c++) {
        const item=table.rows[r].cells[c];
        line.push(item);
        item.classList.add('range-cell');
        if(r===top)item.style.setProperty('--rt','2px');
        if(r===bottom)item.style.setProperty('--rb','-2px');
        if(c===left)item.style.setProperty('--rl','2px');
        if(c===right)item.style.setProperty('--rr','-2px');
      }
      cells.push(line);
    }
    gridRange={anchor,head,cells};
    wysiwyg.focus({preventScroll:true});
    getSelection().collapse(cells[0][0],0);
  }

  function selectAxis(cell,axis) {
    const rows=cell.closest('table').rows, r=cell.parentElement.rowIndex,c=cell.cellIndex;
    selectCells(rows[axis==='row'?r:0].cells[axis==='column'?c:0],
      rows[axis==='row'?r:rows.length-1].cells[axis==='column'?c:rows[0].cells.length-1]);
  }

  function selectionGrid() {
    if (gridRange && !gridRange.anchor.isConnected) clearRange();
    const sel=getSelection();
    if (!gridRange && !sel.isCollapsed) {
      const a=cellAt(sel.anchorNode), b=cellAt(sel.focusNode);
      if (a && b && a!==b) selectCells(a,b);
    }
    return gridRange;
  }

  function eraseCells() {
    const {cells}=gridRange;
    rememberSelection();
    clearRange();
    for(const row of cells) for(const cell of row) cell.innerHTML='<br>';
    focusCell(cells[0][0]);
    notifyChange();
  }

  let copyMarkdown=false, clipboardWritten=false;
  function copyCells(e) {
    if (!e.clipboardData || !selectionGrid()) return;
    e.preventDefault();
    const {cells}=gridRange;
    const text=cells.map(row=>row.map(c=>{
      const value=c.textContent.replace(/[\t\r\n]/g,' ');
      return value.includes('"') ? '"'+value.replaceAll('"','""')+'"' : value;
    }).join('\t')).join('\n');
    const table=document.createElement('table');
    table.dataset.qboxRange='true';
    for(const row of cells) {
      const tr=table.insertRow();
      for(const c of row) {
        const clone=document.createElement(c.localName);
        clone.style.textAlign=c.style.textAlign;
        if (copyMarkdown) clone.append(...Array.from(c.childNodes,n=>n.cloneNode(true)));
        else clone.textContent=c.textContent;
        tr.append(clone);
      }
    }
    e.clipboardData.setData('text/plain',copyMarkdown?serializeTable(table).join('\n'):text);
    if(!copyMarkdown)e.clipboardData.setData('text/html',table.outerHTML);
    clipboardWritten=true;
    if(e.type==='cut') eraseCells();
  }
  wysiwyg.addEventListener('copy',copyCells);
  wysiwyg.addEventListener('cut',copyCells);

  wysiwyg.addEventListener('pointerdown',e=>{
    if (e.button!==0) return;
    const cell=cellAt(e.target), start=gridRange?.anchor || currentCell();
    if (cell && e.shiftKey && start && start.closest('table')===cell.closest('table')) {
      e.preventDefault();
      selectCells(start,cell);
      return;
    }
    clearRange();
    rangeStart=cell;
    if (cell) return;
    let wrap=e.target.closest('.grid-block');
    if (e.target===wysiwyg) {
      wrap=[...wysiwyg.querySelectorAll('.grid-block')].find(block=>{
        const b=block.getBoundingClientRect();
        return e.clientY>=b.top && e.clientY<b.bottom && e.clientX>=b.right;
      });
    }
    if (!wrap || e.clientY>=wrap.getBoundingClientRect().top+wrap.clientHeight) return;
    e.preventDefault();
    outsideTable(wrap,e.clientY<wrap.querySelector('table').getBoundingClientRect().top);
  });
  document.addEventListener('pointermove',e=>{
    if(!rangeStart || !(e.buttons&1)) return;
    const target=cellAt(document.elementFromPoint(e.clientX,e.clientY));
    if (target && (target!==rangeStart || gridRange)) selectCells(rangeStart,target);
  });
  document.addEventListener('selectstart',e=>{if(rangeStart && gridRange)e.preventDefault();});
  function finishRange() {
    if (rangeStart && gridRange) getSelection().collapse(gridRange.cells[0][0],0);
    rangeStart=null;
  }
  document.addEventListener('pointerup',finishRange);
  document.addEventListener('pointercancel',finishRange);
  window.addEventListener('blur',finishRange);
  function insertBlock(block) {
    let row = findCurrentBlock();
    if (row?.matches('pre')) return;
    if (!row) wysiwyg.append(block);
    else if (row.matches('p') && !row.textContent) row.replaceWith(block);
    else if (row.matches('p') && getSelection().isCollapsed) {
      const range = getSelection().getRangeAt(0).cloneRange();
      if (row.contains(range.startContainer)) {
        range.setEnd(row,row.childNodes.length);
        const tail = range.extractContents();
        row.after(block);
        if (tail.textContent) {
          const next = document.createElement('p');
          next.append(tail);
          block.after(next);
        }
        if (!row.textContent) row.remove();
      } else row.after(block);
    } else row.after(block);
    if (block.matches('.grid-block')) {
      // 相邻管道表格必须用空行隔开，否则回读会把第二张表的表头吞成数据行。
      if (block.previousElementSibling?.matches('.grid-block')) block.before(makeRow('p',''));
      if (block.nextElementSibling?.matches('.grid-block')) block.after(makeRow('p',''));
      if (!block.nextElementSibling) block.after(makeRow('p',''));
      focusCell(block.querySelector('th'));
    } else afterBlock(block);
  }

  function insertStructure(cmd,arg) {
    const [r,c] = (arg || '3x3').split('x').map(Number);
    const block = cmd==='divider' ? document.createElement('hr') :
      tableElement(Array.from({length:r},()=>Array(c).fill('')));
    if (!isSourceMode) insertBlock(block);
    else {
      const lines = sourceToMarkdown().split('\n');
      const pos = getSourceCaretPosition();
      let idx = pos.line + (lines[pos.line]?.trim()?1:0);
      // 源码中的插入点要越过整张表，不能把余下的数据行拆成普通段落。
      let start=pos.line;
      while (start>0 && splitTableRow(lines[start-1])) start--;
      const header=splitTableRow(lines[start]||'');
      if (header && isTableSep(lines[start+1]||'',header.length)) {
        let end=start+2;
        while (end<lines.length && splitTableRow(lines[end])) end++;
        idx=Math.max(idx,end);
      }
      if (cmd==='table' && idx>0 && splitTableRow(lines[idx-1])) {
        lines.splice(idx,0,'');
        idx++;
      }
      const md = cmd==='divider' ? ['---',''] : serializeTable(block.firstChild);
      if (cmd==='table' && (idx>=lines.length || splitTableRow(lines[idx+(lines[idx]===''?1:0)] || ''))) md.push('');
      lines.splice(idx, lines[idx]===''?1:0, ...md);
      renderSourceFromMarkdown(lines.join('\n'));
      setSourceCaretPosition(cmd==='divider'?idx+1:idx,cmd==='divider'?0:2);
    }
  }

  function addRow(table, index) {
    const row = table.tBodies[0].insertRow(index-1);
    for (const header of table.rows[0].cells) {
      const cell = row.insertCell();
      cell.style.textAlign = header.style.textAlign;
      cell.innerHTML = '<br>';
    }
    return row;
  }

  function addColumn(table, index) {
    for (const row of table.rows) {
      const cell = document.createElement(row.rowIndex?'td':'th');
      cell.innerHTML = '<br>';
      row.insertBefore(cell,row.cells[index] || null);
    }
  }

  function tableAction(cell, op, target) {
    if (!cell?.isConnected) return;
    clearRange();
    rememberSelection();
    const table=cell.closest('table'), wrap=table.parentElement;
    let r=cell.parentElement.rowIndex, c=cell.cellIndex;
    const rows=table.rows, cols=rows[0].cells.length;
    hideTableTools();
    switch (op) {
      case 'above': r=Math.max(1,r); addRow(table,r); break;
      case 'below': addRow(table,++r); break;
      case 'appendRow': r=rows.length; c=0; addRow(table,r); break;
      case 'before': addColumn(table,c); break;
      case 'after': addColumn(table,++c); break;
      case 'appendColumn': c=cols; addColumn(table,c); break;
      case 'left': case 'center': case 'right':
        for (const row of rows) row.cells[c].style.textAlign=op;
        break;
      case 'moveRow':
        if (!r || target<1 || target>=rows.length || target===r) return;
        rows[r].parentElement.insertBefore(rows[r],rows[target+(target>r?1:0)] || null);
        r=target;
        break;
      case 'moveColumn':
        if (target<0 || target>=cols || target===c) return;
        for (const row of rows) row.insertBefore(row.cells[c],row.cells[target+(target>c?1:0)] || null);
        c=target;
        break;
      case 'deleteRow':
        if (!r) return;
        table.deleteRow(r);
        r=Math.min(r,rows.length-1);
        break;
      case 'deleteColumn':
        if (cols===1) return;
        for (const row of rows) row.deleteCell(c);
        c=Math.min(c,cols-2);
        break;
      case 'deleteTable': {
        const p=makeRow('p','');
        wrap.replaceWith(p);
        caret(rowsOf(wysiwyg).indexOf(p),0);
        notifyChange();
        return;
      }
      default: return;
    }
    focusCell(rows[r].cells[c]);
    notifyChange();
  }

  function tableKeys(e, cell) {
    const table=cell.closest('table'), rows=table.rows, count=rows[0].cells.length;
    let r=cell.parentElement.rowIndex,c=cell.cellIndex;
    if (e.key==='Escape') {
      hideTableTools();
      afterBlock(table.parentElement);
      return true;
    }
    if (!e.shiftKey && getSelection().isCollapsed && (e.key==='ArrowUp' || e.key==='ArrowDown')) {
      const up=e.key==='ArrowUp', offset=selectionAt()[0].offset;
      if (up && r===0 && !offset) { outsideTable(table.parentElement,true); return true; }
      if (!up && r===rows.length-1 && offset===cell.textContent.length) { afterBlock(table.parentElement); return true; }
    }
    if (!['Tab','Enter'].includes(e.key)) return false;
    if (e.key==='Enter') r++;
    else {
      c+=e.shiftKey?-1:1;
      if (c<0) { if (!r) return true; c=count-1; r--; }
      if (c===count) { c=0; r++; }
    }
    const grow = r===rows.length;
    if (grow) addRow(table,r);
    focusCell(rows[r].cells[c]);
    if (grow) notifyChange();
    return true;
  }

  // 手柄和菜单独立于 contenteditable，避免保存、全选或撤销把操作按钮写进正文。
  const tools = document.createElement('div');
  tools.id='table-tools';
  document.body.append(tools);
  let hoverCell=null, drag=null, hideTimer=0;
  function hideTableTools() {
    clearTimeout(hideTimer);
    tools.replaceChildren();
    tools.className='';
    hoverCell=null;
    drag=null;
  }

  function toolButton(label,hint,action) {
    const b=document.createElement('button');
    b.type='button';
    b.textContent=label;
    b.title=hint;
    b.setAttribute('aria-label',hint);
    b.tabIndex=-1;
    b.onmousedown=e=>e.preventDefault();
    b.onclick=action;
    tools.append(b);
    return b;
  }

  function menuFor(cell,x,y,axis='') {
    hideTableTools();
    tools.className='grid-menu';
    const r=cell.parentElement.rowIndex, c=cell.cellIndex, table=cell.closest('table');
    function action(label,op,index,disabled=false) {
      const b=toolButton(label,label,()=>tableAction(cell,op,index));
      b.disabled=disabled;
    }
    if (axis!=='column') {
      action('上方插入行','above',null,!r);
      action('下方插入行','below');
      action('上移行','moveRow',r-1,r<=1);
      action('下移行','moveRow',r+1,!r || r===table.rows.length-1);
      action('删除行','deleteRow',null,!r);
    }
    if (axis!=='row') {
      const n=cell.parentElement.cells.length;
      action('左侧插入列','before');
      action('右侧插入列','after');
      action('左移列','moveColumn',c-1,!c);
      action('右移列','moveColumn',c+1,c===n-1);
      action('左对齐','left');
      action('居中','center');
      action('右对齐','right');
      action('删除列','deleteColumn',null,n===1);
    }
    toolButton('全选表格','选中整张表',()=>{ hideTableTools(); selectAxis(cell,'table'); });
    for(const [label,md] of [['复制',false],['复制 Markdown',true]]) {
      toolButton(label,label,()=>{
        hideTableTools();
        if (!gridRange) selectAxis(cell,'table');
        copyMarkdown=md;
        try { document.execCommand('copy'); } finally { copyMarkdown=false; }
      });
    }
    action('删除表格','deleteTable');
    const top=Number(document.body.dataset.clipTop||0);
    const bottom=Math.min(innerHeight,Number(document.body.dataset.clipBottom||innerHeight));
    tools.style.maxHeight=Math.max(42,bottom-top-6)+'px';
    tools.style.left=Math.max(2,Math.min(x,innerWidth-tools.offsetWidth-4))+'px';
    tools.style.top=Math.max(top+2,Math.min(y,bottom-tools.offsetHeight-3))+'px';
  }

  function showHandles(cell) {
    if (drag || tools.className==='grid-menu') return;
    clearTimeout(hideTimer);
    if (cell===hoverCell) return;
    hideTableTools();
    hoverCell=cell;
    const table=cell.closest('table');
    const box=table.parentElement.getBoundingClientRect(), rect=cell.getBoundingClientRect();
    const x=Math.min(box.right-30,Math.max(box.left+12,(rect.left+rect.right)/2-9));
    const y=(rect.top+rect.bottom)/2-9;
    const top=Math.max(0,Number(document.body.dataset.clipTop||0));
    const bottom=Math.min(innerHeight,Number(document.body.dataset.clipBottom||innerHeight));
    function place(b,left,top) {
      b.className='grid-handle';
      b.style.left=left+'px'; b.style.top=top+'px';
    }
    function grip(axis,label,left,top) {
      const b=toolButton(label,(axis==='row'?'行':'列')+'操作 · 拖动排序',()=>{});
      place(b,left,top);
      b.onpointerdown=e=>{
        if(e.button!==0)return;
        e.preventDefault();
        drag={cell,axis,x:e.clientX,y:e.clientY};
        b.setPointerCapture(e.pointerId);
      };
      b.onpointermove=e=>{
        if (!drag) return;
        const target=document.elementFromPoint(e.clientX,e.clientY)?.closest('td,th');
        const near=target?.closest('table')===table;
        b.style.cursor=near?'grabbing':'grab';
        if(near) {
          const rect=target.getBoundingClientRect();
          place(b,axis==='row'?left:rect.left+rect.width/2-9,axis==='row'?rect.top+rect.height/2-9:top);
        }
      };
      b.onpointercancel=hideTableTools;
      b.onpointerup=e=>{
        if(!drag)return;
        const click=Math.hypot(e.clientX-drag.x,e.clientY-drag.y)<5;
        drag=null;
        if(click){selectAxis(cell,axis);menuFor(cell,left,top,axis);return;}
        const target=document.elementFromPoint(e.clientX,e.clientY)?.closest('td,th');
        if(target?.closest('table')!==table){hideTableTools();return;}
        tableAction(cell,axis==='row'?'moveRow':'moveColumn',axis==='row'?target.parentElement.rowIndex:target.cellIndex);
      };
    }
    grip('row','⋮⋮',box.left,y);
    grip('column','⋯',x,Math.max(top,box.top));
    const bounds=table.getBoundingClientRect();
    const addCol=toolButton('+','追加一列',()=>tableAction(cell,'appendColumn'));
    // 将追加按钮限定在边缘中间，四角和其余留白仍可用于定位正文。
    const visibleTop=Math.max(top,bounds.top), visibleBottom=Math.min(bottom,bounds.bottom);
    const h=Math.min(42,Math.max(18,visibleBottom-visibleTop-32));
    place(addCol,box.right-19,(visibleTop+visibleBottom-h)/2);
    addCol.style.height=h+'px';
    const addRow=toolButton('+','追加一行',()=>tableAction(cell,'appendRow'));
    const w=Math.min(64,Math.max(18,box.width-96));
    place(addRow,box.left+(box.width-w)/2,Math.min(bottom,bounds.bottom+19)-18);
    addRow.style.width=w+'px';
    place(toolButton('⤢','全选表格',()=>selectAxis(cell,'table')),box.left,Math.max(top,box.top));
  }

  document.addEventListener('pointermove',e=>{
    if (drag || tools.className==='grid-menu' || tools.contains(e.target)) return;
    const cell=e.target.closest('#wysiwyg td,#wysiwyg th');
    if (cell) showHandles(cell);
    else if (hoverCell && !e.target.closest('.grid-block')) {
      clearTimeout(hideTimer);
      hideTimer=setTimeout(hideTableTools,180);
    }
  });
  document.addEventListener('pointerdown',e=>{
    if (!tools.contains(e.target)) hideTableTools();
  },true);
  document.addEventListener('contextmenu',e=>{
    const cell=e.target.closest('#wysiwyg td,#wysiwyg th');
    if (!cell) return;
    e.preventDefault();
    if (gridRange && !cell.classList.contains('range-cell')) clearRange();
    menuFor(cell,e.clientX,e.clientY);
  });
  document.addEventListener('scroll',e=>{
    if (!tools.contains(e.target) && !drag) hideTableTools();
  },true);
  window.addEventListener('resize',hideTableTools);
  document.addEventListener('mouseleave',()=>{ if (!drag && !tools.className) hideTableTools(); });
  document.addEventListener('selectionchange',()=>{
    const cell = currentCell();
    if (activeCell===cell) return;
    activeCell?.classList.remove('active-cell');
    activeCell=cell;
    cell?.classList.add('active-cell');
  });
  let activeCell=null;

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
      if (headerCells && i + 1 < lines.length && isTableSep(lines[i + 1],headerCells.length)) {
        const separators=splitTableRow(lines[i+1]);
        const rows = [headerCells];
        i += 2;
        while (i < lines.length && lines[i].trim() !== '') {
          const r = splitTableRow(lines[i]);
          if (!r) break;
          rows.push(r);
          i++;
        }
        html.push(tableElement(rows,separators,true).outerHTML);
        if (i===lines.length) html.push('<p><br></p>');
        continue;
      }

      if (listPattern.test(line)) {
        const items = parseList(lines, i);
        const box = document.createElement('div');
        box.append(buildRows(items));
        html.push(box.innerHTML);
        i += items.length;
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
        const width = node.dataset.width;
        if (src) lines.push('![' + alt + (width?'|'+width:'') + '](' + src + ')');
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
      if (tag === 'UL' || tag === 'OL') {
        serializeList(node, lines);
        continue;
      }
      if (node.matches('.grid-block')) {
        // 保留浏览器或输入法意外写在表格两侧的内容，也保护相邻表格的 Markdown 边界。
        if (node.previousSibling?.matches?.('.grid-block')) lines.push('');
        for (const child of node.childNodes) {
          if (child.nodeName==='TABLE') lines.push(...serializeTable(child));
          else if (child.textContent) lines.push(serializeInlineNode(child,false));
        }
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
      if (rows[i].matches('pre,hr,.inline-img-block')) continue;
      const cell=rows[i].matches('.grid-block') && currentCell();
      if (rows[i].matches('.grid-block') && (!cell || a.line!==b.line || a.cellRow!==b.cellRow || a.cellCol!==b.cellCol)) continue;
      const row = cell || bodyOf(rows[i]);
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
    return Array.from(ed.children).flatMap(el => el.matches('ul,ol') ? Array.from(el.querySelectorAll('li')) : [el]);
  }

  function bodyOf(row) {
    if (row.matches('li')) return row.querySelector(':scope > .list-text') || row;
    if (row.matches('pre')) return row.querySelector(':scope > code') || row;
    return row;
  }

  // 删除末字后 Chromium 可能移除 .list-text 容器，只留下复选框和 <br>；
  // 仅修复当前受影响的单个待办行，保留勾选状态、子列表与输入法组词过程。
  function repairTodoBody(row) {
    if (!row || !row.matches('.todo-item')) return null;
    let body = row.querySelector(':scope > .list-text');
    if (body) {
      if (!body.firstChild) body.innerHTML = '<br>';
      return body;
    }
    body = document.createElement('span');
    body.className = 'list-text todo-text';
    const checkbox = row.querySelector(':scope > input[type="checkbox"]');
    for (const node of Array.from(row.childNodes)) {
      if (node === checkbox || (node.nodeType === Node.ELEMENT_NODE && node.matches('input[type="checkbox"], ul, ol'))) continue;
      body.appendChild(node);
    }
    if (!body.firstChild) body.innerHTML = '<br>';
    if (checkbox && checkbox.nextSibling) row.insertBefore(body, checkbox.nextSibling);
    else if (checkbox) row.appendChild(body);
    else row.insertBefore(body, row.firstChild);
    const range = document.createRange();
    range.setStart(body, 0);
    range.collapse(true);
    const sel = getSelection();
    sel.removeAllRanges();
    sel.addRange(range);
    return body;
  }

  // 读取列表行正文 HTML 时确保绝不把待办直属复选框或子列表当作正文复制。
  function rowBodyHtml(row) {
    const body = row.querySelector(':scope > .list-text');
    if (body) return body.innerHTML;
    if (!row.matches('.todo-item')) return bodyOf(row).innerHTML;
    const clone = row.cloneNode(true);
    for (const child of Array.from(clone.querySelectorAll(':scope > input[type="checkbox"], :scope > ul, :scope > ol')))
      child.remove();
    return clone.innerHTML || '<br>';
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
        line += row.tagName === 'UL' || row.tagName === 'OL' ? row.querySelectorAll('li').length : 1;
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
      const owner = (node.parentElement === ed ? node : (node.nodeType === 1 ? node : node.parentElement)?.closest('li'));
      const line = owner ? rows.indexOf(owner) : rows.findIndex(row => row.contains(node));
      if (line < 0) return { line: 0, offset: 0 };
      const r = document.createRange();
      const cell=(node.nodeType===1?node:node.parentElement)?.closest('td,th');
      if (cell) {
        r.selectNodeContents(cell);
        r.setEnd(node,offset);
        return {line,cellRow:cell.parentElement.rowIndex,cellCol:cell.cellIndex,offset:r.toString().length};
      }
      r.selectNodeContents(rows[line]);
      r.setEnd(node, offset);
      return { line, offset: r.toString().length };
    }
    const range = sel.getRangeAt(0);
    const start = point(range.startContainer, range.startOffset);
    const end = range.collapsed ? {...start} : point(range.endContainer, range.endOffset);
    if (!range.collapsed && sel.anchorNode === range.endContainer && sel.anchorOffset === range.endOffset)
      start.backward = true;
    return [start,end];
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
    const locate = ({line, offset,cellRow,cellCol}) => {
      const row = rows[Math.min(line, rows.length - 1)];
      const cell = cellRow!=null && row.querySelector('table')?.rows[cellRow]?.cells[cellCol];
      return textPoint(cell || bodyOf(row),offset);
    };
    const [a,b] = points[0].backward ? [points[1],points[0]] : points;
    getSelection().setBaseAndExtent(...locate(a), ...locate(b));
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
      next += row.matches('.grid-block') ? (row.querySelector('table')?.rows.length || 0) + 1 : bodyOf(row).textContent.split('\n').length + (code ? 2 : 0);
    }
    return points.map(({line, offset,cellRow,cellCol,backward}) => {
      const index = toSource ? line : Math.max(0, starts.findLastIndex(n => n <= line));
      const row = rows[index];
      if (!row) return {line, offset};
      if(row.matches('.grid-block')) {
        const table=row.querySelector('table'), base=starts[index];
        const delta=toSource ? cellRow||0 : line-base;
        const r=Math.min(table.rows.length-1,toSource?delta:Math.max(0,delta-1));
        const target=base+r+(r?1:0);
        const raw=lines[target]||'';
        const cols=splitTableRow(raw,true)||[0];
        const c=Math.min(table.rows[r].cells.length-1,toSource?cellCol||0:Math.max(0,cols.findLastIndex(n=>n<=offset)));
        const text=table.rows[r].cells[c].textContent;
        let pos=cols[c]||0,count=0;
        while(count<text.length && (toSource ? count<offset : pos<offset)) {
          const at=raw.indexOf(text[count],pos);
          if(at<0 || (!toSource && at>=offset))break;
          pos=at+1;count++;
        }
        return toSource ? {line:target,offset:pos,backward} : {line:index,cellRow:r,cellCol:c,offset:count,backward};
      }
      // 高亮切色产生的零宽占位不会进入 Markdown，映射时扣除它们。
      if (toSource) offset = bodyOf(row).textContent.slice(0, offset).replace(/\u200B/g, '').length;
      const text = bodyOf(row).textContent.replace(/\u200B/g, '');
      const part = toSource ? text.slice(0, offset).split('\n').length - 1 : Math.max(0, line - starts[index]);
      const parts = text.split('\n'), visible = parts[part] || '';
      const prior = parts.slice(0, part).reduce((n, s) => n + s.length + 1, 0);
      const raw = lines[starts[index] + part] || '';
      const prefix = row.matches('li,.todo-item,h1,h2,h3,blockquote') ? (raw.match(/^\s*(?:[-*] \[[ xX]\] |[-*] |\d+\. |#{1,3} |> )/)?.[0].length || 0) : 0;
      let pos = prefix, count = 0;
      while (count < visible.length && (!toSource || count < offset - prior)) {
        const hit = raw.indexOf(visible[count], pos);
        if (hit < 0 || (!toSource && hit >= offset)) break;
        pos = hit + 1;
        count++;
      }
      return toSource ? {line: starts[index] + part, offset: pos, backward:points[0].backward} : {line: index, offset: prior + count, backward:points[0].backward};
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
    if (current && current.md === md) {
      // 相同输入可能经 execCommand 和 input 各通知一次，复用已有快照。
      rememberSelection();
      return;
    }
    if (current) {
      // 连续同段输入合并为一次撤销，移动光标、切换格式或换行均重新分组。
      const now = performance.now(), [start,end] = current.points || [];
      const merge = typing && now - lastTyping < 600 && typingEnd && start && end &&
        start.line === end.line && start.offset === end.offset &&
        start.cellRow === typingEnd.cellRow && start.cellCol === typingEnd.cellCol &&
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
    clearRange();
    typingEnd = null;
    hideTableTools();
    const from = redo ? redoStack : undoStack;
    if (!from.length || !current) return;
    const target = from.pop();
    (redo ? undoStack : redoStack).push(current);
    restoring = true;
    try {
      closeTagPopup();
      pendingHighlightColor = null;
      if (isSourceMode) renderSourceFromMarkdown(target.md);
      else {
        wysiwyg.innerHTML = target.html ?? markdownToWysiwygHtml(target.md);
        wysiwyg.querySelectorAll('.active-cell').forEach(c=>c.classList.remove('active-cell'));
      }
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
    const box=e.target.closest('.inline-img-block');
    if (box && e.ctrlKey && !isSourceMode) {
      e.preventDefault();
      resizeImage(box,box.querySelector('img').getBoundingClientRect().width*(e.deltaY<0?1.1:1/1.1));
      notifyChange();
      return;
    }
    if (!inline || e.ctrlKey || tools.contains(e.target) || (e.target.closest('.grid-block') && (e.shiftKey || Math.abs(e.deltaX)>Math.abs(e.deltaY)))) return;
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
      const line = extractLineText(source.children[pos.line] || source);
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
    clearRange();
    hideTableTools();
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
      if (el.lastElementChild.matches('.inline-img-block,hr,.grid-block')) el.append(makeRow('p',''));
      const rows = rowsOf(el);
      caret(rows.length - 1, bodyOf(rows.at(-1)).textContent.length);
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
    if (row.matches('.todo-item')) return 'todo';
    if (row.matches('li')) return row.parentElement.localName;
    return row.localName;
  }

  function makeRow(kind, html, checked = false) {
    const row = document.createElement(listKind(kind) ? 'li' : kind);
    if (listKind(kind)) {
      row.innerHTML = '<span class="list-text"></span>';
      if (kind === 'todo') {
        row.className = 'todo-item';
        row.dataset.checked = String(checked);
        row.firstChild.classList.add('todo-text');
        row.insertAdjacentHTML('afterbegin','<input type="checkbox" contenteditable="false"' + (checked ? ' checked' : '') + '>');
      }
    }
    bodyOf(row).innerHTML = html || '<br>';
    return row;
  }

  // 一项对应一行。列表容器只表达层级，正文与子列表分开，光标偏移不包含子项。
  const listPattern = /^([ \t]*)(?:(\d+)\.\s+|[-*]\s+(?:\[([ xX])\](?:\s+|$))?)(.*)$/;
  const listKind = kind => ['ul','ol','todo'].includes(kind);

  function parseList(lines, start, render = true) {
    const items = [], indents = [];
    for (let i = start; i < lines.length; i++) {
      const m = lines[i].match(listPattern);
      if (!m) break;
      const width = m[1].replace(/\t/g, '    ').length;
      while (indents.length && indents.at(-1) > width) indents.pop();
      if (!indents.length || indents.at(-1) < width) indents.push(width);
      const kind = m[2] ? 'ol' : m[3] != null ? 'todo' : 'ul';
      items.push({kind, depth: indents.length-1, start: Number(m[2] || 1),
        node:render ? makeRow(kind, renderInlinesHtml(m[4]), m[3] != null && m[3] !== ' ') : null});
    }
    return items;
  }

  function buildRows(items) {
    const fragment = document.createDocumentFragment(), stack = [];
    for (const item of items) {
      const {kind,node} = item;
      if (!listKind(kind)) { stack.length=0; fragment.append(node); continue; }
      const depth = Math.max(0,Math.min(item.depth,stack.length));
      stack.length = Math.min(stack.length,depth+1);
      if (stack[depth]?.kind !== kind) {
        const list = document.createElement(kind === 'ol' ? 'ol' : 'ul');
        if (kind === 'ol') list.start = item.start ?? 1;
        if (kind === 'todo') list.className = 'tasks';
        (depth ? stack[depth-1].list.lastElementChild : fragment).append(list);
        stack[depth] = {kind,list};
      }
      stack[depth].list.append(node);
    }
    return fragment;
  }

  function serializeList(list, lines, indent = '') {
    let index = list.start ?? 1;
    for (const item of list.children) {
      if (item.tagName !== 'LI') continue;
      const marker = list.tagName === 'OL' ? index++ + '. ' : '- ';
      const check = item.matches('.todo-item') ? (item.dataset.checked === 'true' ? '[x] ' : '[ ] ') : '';
      lines.push(indent + marker + check + serializeChildrenInlines(bodyOf(item)));
      for (const child of item.children)
        if (child.matches('ul,ol')) serializeList(child, lines, indent + ' '.repeat(marker.length));
    }
  }

  function describeRow(row) {
    const kind = rowKind(row);
    if (!listKind(kind)) return {kind, node:row.cloneNode(true), depth:0};
    let depth = 0;
    for (let list = row.parentElement; list.parentElement?.matches('li'); list = list.parentElement.parentElement) depth++;
    return {kind,depth,start:row.parentElement.start, node:makeRow(kind,rowBodyHtml(row),row.dataset.checked==='true')};
  }

  // 只替换与选区接壤的列表，不重建正文里的图片、表格和其它无关节点。
  function replaceRows(first, last, replacements, points) {
    const rows = rowsOf(wysiwyg);
    let lo=first, hi=last;
    while (lo && rows[lo-1].matches('li')) lo--;
    while (hi+1<rows.length && rows[hi+1].matches('li')) hi++;
    const entries = rows.slice(lo,hi+1).map(describeRow);
    const next = replacements.map(([kind,node,depth,start],i) => {
      const old = entries[Math.min(first+i,last)-lo];
      return {kind,node,depth:depth ?? old.depth,start:start ?? old.start};
    });
    entries.splice(first-lo,last-first+1,...next);
    const top = row => { while (row.parentElement !== wysiwyg) row = row.parentElement; return row; };
    const range = document.createRange();
    range.setStartBefore(top(rows[lo]));
    range.setEndAfter(top(rows[hi]));
    range.deleteContents();
    range.insertNode(buildRows(entries));
    if (points) restoreSelection(points);
  }

  function shiftList(out, exit = false) {
    const points = selectionAt();
    if (!points) return false;
    let [first,last] = selectedLines(points);
    const rows = rowsOf(wysiwyg);
    if (!rows[first]?.matches('li')) return false;
    const base = describeRow(rows[first]).depth;
    // 移动整个子树，选区末尾未选中的后代也随父项一起移动。
    while (rows[last+1]?.matches('li') && describeRow(rows[last+1]).depth > base) last++;
    const items = rows.slice(first,last+1).map(describeRow);
    if (items.some(x=>!listKind(x.kind) || x.depth<base)) return true;
    if (!out && (!rows[first-1]?.matches('li') || describeRow(rows[first-1]).depth<base)) return true;
    if (out && !base && !exit) return true;
    const next = items.map(x => out && !x.depth
      ? ['p',makeRow('p',rowBodyHtml(x.node))]
      : [x.kind,x.node,x.depth+(out?-1:1),x.depth===base?1:x.start]);
    replaceRows(first,last,next,points);
    return true;
  }

  // 源码的结构命令复用同一套列表算法，仅回写相邻列表，不格式化其它源码。
  function sourceListAction(out, exit) {
    const lines=sourceToMarkdown().split('\n'), pts=selectionAt(source);
    if (!pts || source.children[pts[0].line]?.matches('.src-code') || !listPattern.test(lines[pts[0].line])) return false;
    let lo=pts[0].line;
    while (lo && listPattern.test(lines[lo-1])) lo--;
    const items=parseList(lines,lo,false);
    const [first,end]=selectedLines(pts);
    let last=end-lo;
    const base=items[first-lo].depth;
    if (last>=items.length) return false;
    while (items[last+1]?.depth>base) last++;
    if ((!out && !(items[first-lo-1]?.depth>=base)) || (out && !base && !exit)) return true;
    const raw=lines.slice(lo,lo+items.length);
    if(items.slice(first-lo,last+1).some(x=>x.depth<base))return true;
    // 只改前缀。源码正文可能含未完成的语法，不能经过富文本渲染再反推。
    const stack=[];
    const rebuilt=items.map((item,i)=>{
      const changed=i>=first-lo && i<=last;
      const depth=item.depth+(changed?(out?-1:1):0);
      const m=raw[i].match(listPattern);
      if(depth<0){ stack.length=0; return m[4]; }
      const d=Math.min(stack.length,depth);
      stack.length=Math.min(stack.length,d+1);
      const prev=stack[d];
      const ordinal=prev?.kind==='ol' ? prev.ordinal+1 : changed && item.depth===base ? 1 : item.start;
      const indent=d ? stack[d-1].indent+stack[d-1].width : 0;
      const marker=m[2] ? ordinal+'. ' : raw[i].slice(m[1].length,raw[i].length-m[4].length);
      stack[d]={kind:item.kind,ordinal,indent,width:m[2]?marker.length:2};
      return ' '.repeat(indent)+marker+m[4];
    });
    for (const pt of pts) {
      const n=pt.line-lo;
      if (rebuilt[n]!=null) pt.offset=Math.max(0,pt.offset+rebuilt[n].length-raw[n].length);
    }
    lines.splice(lo,items.length,...rebuilt);
    renderSourceFromMarkdown(lines.join('\n'));
    restoreSelection(pts);
    return true;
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
    if (selected.some(row => row.matches('.grid-block,hr,pre,.inline-img-block'))) return;
    const kind = target === 'heading' ? ({h1:'h2',h2:'h3',h3:'p'}[rowKind(selected[0])] || 'h1')
      : selected.every(row => rowKind(row) === target) ? 'p' : target;
    replaceRows(first, last, selected.map(row => [kind, makeRow(kind, bodyOf(row).innerHTML, row.dataset.checked === 'true')]), points);
  }

  // 光标两侧分别保留原有行内格式；跨行替换只丢弃选中的部分。
  function replaceVisualSelection(parts, exitEmpty = false, rich = null) {
    const points = selectionAt();
    if (!points) return;
    const [a,b] = points, rows = rowsOf(wysiwyg);
    const first = rows[a.line], last = rows[b.line];
    const kind = rowKind(first);
    if (first.matches('.inline-img-block,hr,.grid-block') || last.matches('.inline-img-block,hr,.grid-block')) return;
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
    // 父项末尾回车要在整个子树后创建同级项，不能把子项转交给新空行。
    if (exitEmpty && first===last && first.matches('li') && range.collapsed && left && !right && first.querySelector('ul,ol')) {
      const next=makeRow(kind,'');
      first.after(next);
      caret(rowsOf(wysiwyg).indexOf(next),0);
      return;
    }
    if (exitEmpty && first === last && !left && !right) {
      if (first.matches('li')) { shiftList(true,true); return; }
      replaceRows(a.line,b.line,[['p',makeRow('p','')]],null);
      caret(a.line,0);
      return;
    }
    const replacements = parts.map((part, i) => {
      const next = rich?.[i].kind || (['ol','ul','todo','blockquote'].includes(kind) || (!i && first.matches('h1,h2,h3')) ? kind : 'p');
      const html = (i ? '' : left) + (rich ? part : escHtml(part)) + (i === parts.length-1 ? right : '');
      return [next,makeRow(next,html,!i && first.dataset.checked==='true'),rich?.[i].depth,rich?.[i].start];
    });
    replaceRows(a.line,b.line,replacements,null);
    const lastLength=rich ? makeRow('p',parts.at(-1)).textContent.length : parts.at(-1).length;
    caret(a.line+parts.length-1,lastLength+(parts.length===1?a.offset:0));
  }

  function buildInlineImageHtml(relPath, alt = '') {
    const safeRel = (relPath || '').replace(/\\/g, '/').replace(/^\/+/, '');
    const fileName = safeRel.startsWith('assets/') ? safeRel.slice(7) : safeRel;
    const url = 'https://qbox-assets.local/' + encodeURI(fileName);
    const suffix=alt.match(/\|(100%|\d{2,4})$/);
    let width='';
    if (suffix && (suffix[1]==='100%' || (+suffix[1]>=48 && +suffix[1]<=4096))) {
      width=suffix[1];
      alt=alt.slice(0,suffix.index);
    }
    const attrs=width?' data-width="'+width+'" style="width:'+(width==='100%'?width:(+width+2)+'px')+'"':'';
    const buttons=[['minus','−','缩小'],['plus','＋','放大'],['fit','适宽','适应正文宽度'],['reset','重置','恢复默认大小'],['pin','贴图','查看原图']]
      .map(([op,label,title])=>'<button type="button" data-img="'+op+'" data-label="'+label+'" title="'+title+'" aria-label="'+title+'"></button>').join('');
    return '<div class="inline-img-block" contenteditable="false" data-src="' + escHtml(safeRel) + '" data-alt="' + escHtml(alt) + '"'+attrs+'><img loading="lazy" decoding="async" draggable="false" src="' + escHtml(url) + '" alt="' + escHtml(alt) + '" title="双击贴图 · Ctrl + 滚轮缩放"><span class="img-tools">'+buttons+'</span><span class="img-grip" title="拖动调整宽度"></span><button type="button" class="inline-img-del" title="移除图片">&times;</button></div>';
  }

  function resizeImage(box,width) {
    if (!width) {
      delete box.dataset.width;
      box.style.removeProperty('width');
    } else {
      const limit=Math.max(48,Math.min(4096,wysiwyg.clientWidth-10));
      const size=width==='100%'?width:Math.min(limit,Math.max(48,Math.round(width)));
      box.dataset.width=size;
      box.style.width=size==='100%'?size:(size+2)+'px';
    }
    reportHeight();
  }

  wysiwyg.addEventListener('pointerdown',e=>{
    const box=e.target.closest('.inline-img-block');
    const old=wysiwyg.querySelector('.img-selected');
    if(old && old!==box)old.classList.remove('img-selected');
    if (!box || e.button!==0) return;
    box.classList.add('img-selected');
    e.preventDefault();
    const grip=e.target.closest('.img-grip');
    if (!grip) return;
    const x=e.clientX, start=box.querySelector('img').getBoundingClientRect().width;
    const prior=box.dataset.width;
    grip.setPointerCapture(e.pointerId);
    // 拖动只更新预览，松手再生成一个撤销记录，避免每一帧序列化长文。
    grip.onpointermove=move=>resizeImage(box,start+move.clientX-x);
    grip.onlostpointercapture=()=>{
      grip.onpointermove=grip.onlostpointercapture=grip.onpointercancel=null;
      if(box.isConnected)notifyChange();
    };
    grip.onpointercancel=()=>resizeImage(box,prior);
  });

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
      const old = lines.slice(first,last+1).map(line => line.trimStart().match(marker)?.[0] || '');
      const same = old.every(mark => prefix === '1. ' ? /^\d+\. /.test(mark) :
        prefix === '- [ ] ' ? /^[-*] \[/.test(mark) : prefix === '- ' ? /^[-*] $/.test(mark) : mark === prefix);
      const numbers=new Map();
      for (let i=first; i<=last; i++) {
        const indent=lines[i].match(/^\s*/)[0];
        const prev = old[i-first];
        for(const depth of numbers.keys()) if(depth>indent.length) numbers.delete(depth);
        const number=(numbers.get(indent.length)||0)+1;
        numbers.set(indent.length,number);
        const next = cycleHeadings ? ({'# ':'## ', '## ':'### ', '### ':''}[old[0]] ?? '# ')
          : same ? '' : prefix === '1. ' ? number + '. ' : prefix;
        lines[i] = indent + next + lines[i].slice(indent.length+prev.length);
        for (const point of points)
          if (point.line === i) point.offset = Math.max(indent.length+next.length,point.offset+next.length-prev.length);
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
      case 'date':
        if (arg) {
          document.execCommand('insertText', false, arg);
          refreshSourceHighlightPreservingCaret();
          notifyChange();
        }
        break;
      case 'tag':
        requestTagPopup(false, '');
        break;
      case 'toggleMode':
        setMode(!isSourceMode);
        break;
    }
  }

  // 浏览器格式命令可同步触发 input，合并到同一快照，避免一次操作需要撤销两次。
  function executeCommand(cmd,arg) {
    if (isComposing) return;
    clearRange();
    const before=suppressNotify;
    suppressNotify=true;
    try { runCommand(cmd,arg); }
    finally { suppressNotify=before; }
    if (!before && !['tag','toggleMode'].includes(cmd)) notifyChange();
  }

  function runCommand(cmd, arg) {
    if (cmd === 'toggleMode') { setMode(!isSourceMode); return; }
    rememberSelection();
    typingEnd=null;
    if (!selectionAt() && current?.points) restoreSelection(current.points);
    if (cmd==='divider' || cmd==='table') {
      if (isSourceMode && source.children[getSourceCaretPosition().line]?.matches('.src-code')) return;
      activeEditor().focus({preventScroll:true});
      insertStructure(cmd,arg);
      notifyChange();
      return;
    }
    if (isSourceMode) { execCommandInSource(cmd, arg); return; }
    if (currentCell() && ['codeblock','heading','ordered','bullet','todo','quote'].includes(cmd)) return;

    wysiwyg.focus({ preventScroll: true });
    switch (cmd) {
      case 'clear':
        pendingHighlightColor='';
        if (!getSelection().isCollapsed) {
          applyHighlightInWysiwyg('');
          document.execCommand('removeFormat');
        } else {
          applyHighlightInWysiwyg('');
          for(const style of ['bold','italic','underline','strikeThrough'])
            if(document.queryCommandState(style))document.execCommand(style);
        }
        break;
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
      case 'date':
        if (arg) document.execCommand('insertText', false, arg);
        break;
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
    plainPaste=e.ctrlKey && e.shiftKey && e.key.toLowerCase()==='v';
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
      if (!isSourceMode && !e.shiftKey && (k==='x' || k==='c') && selectionGrid()) {
        // 单元格框选时原生文字选区已折叠，浏览器可能不派发 cut。确认复制后才清空。
        e.preventDefault();
        clipboardWritten=false;
        if (document.execCommand('copy') && clipboardWritten && k==='x') eraseCells();
        return;
      }
      if (k==='a') clearRange();
      if (k === 'r' || k === 'p' || (e.shiftKey && (k === 'i' || k === 'j' || k === 'c'))) { e.preventDefault(); return; }
      if (e.key === 'Enter') { e.preventDefault(); post({ type: 'submit' }); return; }
      if (e.key === '/' || e.code === 'Slash') { e.preventDefault(); setMode(!isSourceMode); return; }
      if (k === 'f') { e.preventDefault(); post({ type: 'search' }); return; }
      if (k === '\\' && !isSourceMode) { e.preventDefault(); executeCommand('clear'); return; }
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

    if (e.key==='Escape' && tools.className==='grid-menu') {
      e.preventDefault(); hideTableTools(); clearRange(); return;
    }
    if (!isSourceMode && selectionGrid()) {
      if (e.key==='Backspace' || e.key==='Delete') {
        e.preventDefault(); hideTableTools(); eraseCells(); return;
      }
      if (e.key==='Escape') {
        e.preventDefault(); clearRange(); hideTableTools(); return;
      }
      if (!e.ctrlKey && !e.metaKey && !['Control','Shift','Alt'].includes(e.key)) clearRange();
    } else if (!isSourceMode && !getSelection().isCollapsed && (e.key==='Backspace' || e.key==='Delete')) {
      const sel=getSelection();
      if (cellAt(sel.anchorNode)!==cellAt(sel.focusNode)) { e.preventDefault(); return; }
    }
    if (!isSourceMode && e.key==='Enter' && escapeShell()) { e.preventDefault(); return; }
    const cell = !isSourceMode && currentCell();
    if (cell && tableKeys(e,cell)) { e.preventDefault(); return; }
    if (cell && (e.key==='Backspace'||e.key==='Delete') && getSelection().isCollapsed) {
      const pos=selectionAt()[0];
      if (e.key==='Backspace'?pos.offset===0:pos.offset===cell.textContent.length) e.preventDefault();
      return;
    }
    if (isSourceMode && e.key==='Backspace' && getSelection().isCollapsed) {
      const pos=getSourceCaretPosition(), line=source.children[pos.line];
      const m=line?.textContent.match(listPattern);
      if (m && !line.matches('.src-code') && pos.offset===m[0].length-m[4].length && sourceListAction(true,true)) {
        e.preventDefault(); notifyChange(); return;
      }
    }
    if (!isSourceMode && ['Backspace','Delete','ArrowLeft','ArrowRight'].includes(e.key) && getSelection().isCollapsed) {
      const row=findCurrentBlock(), p=selectionAt()?.[0];
      const previous=['Backspace','ArrowLeft'].includes(e.key);
      const adjacent=previous?row?.previousElementSibling:row?.nextElementSibling;
      if (adjacent?.matches('.grid-block') && p && (previous?p.offset===0:p.offset===row.textContent.length)) {
        e.preventDefault();
        const cells=adjacent.querySelectorAll('td,th');
        focusCell(previous?cells[cells.length-1]:cells[0],previous);
        return;
      }
      const hr=previous?row?.previousElementSibling:row?.nextElementSibling;
      if (hr?.matches('hr') && p && (previous?p.offset===0:p.offset===row.textContent.length)) {
        e.preventDefault();
        if(e.key.startsWith('Arrow')) {
          const dest=previous?hr.previousElementSibling:hr.nextElementSibling;
          if (dest?.matches('p')) caret(rowsOf(wysiwyg).indexOf(dest),previous?dest.textContent.length:0);
        } else { hr.remove(); notifyChange(); }
        return;
      }
    }
    if (e.key === 'Tab' && (isSourceMode ? sourceListAction(e.shiftKey,false) : shiftList(e.shiftKey))) {
      e.preventDefault();
      notifyChange();
      return;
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
          if (a.cellRow==null && b.cellRow==null && a.line === 0 && a.offset === 0 && b.line === rows.length - 1 &&
              b.offset === rows[b.line].textContent.length) {
            e.preventDefault();
            wysiwyg.replaceChildren(makeRow('p',''));
            caret(0,0);
            notifyChange();
            return;
          }
          if (a.line !== b.line && rows.slice(a.line,b.line+1).every(row => !row.matches('pre,.grid-block,hr,.inline-img-block'))) {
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
            shiftList(true,true);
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
      if (e.key==='Enter' && e.shiftKey && findCurrentBlock()?.matches('ul,ol')) {
        e.preventDefault();
        replaceVisualSelection(['',''],true);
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

      if (source.children[idx]?.matches('.src-code')) {
        lines[idx]=head;
        lines.splice(idx+1,0,tail);
        renderSourceFromMarkdown(lines.join('\n'));
        setSourceCaretPosition(idx+1,0);
        notifyChange();
        return;
      }
      const todoEmpty = head.match(/^\s*[-*]\s+\[[ xX]\]\s*$/) && tail.trim() === '';
      const listEmpty = head.match(/^\s*(?:[-*]|\d+\.)\s*$/) && tail.trim() === '';
      const quoteEmpty = head.match(/^\s*>\s*$/) && tail.trim() === '';
      if (!e.shiftKey && (todoEmpty || listEmpty || quoteEmpty)) {
        if (!quoteEmpty && sourceListAction(true,true)) { notifyChange(); return; }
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
      if (om && nextPrefix) {
        let number=Number(om[2])+2;
        for (let i=idx+2;i<lines.length;i++) {
          const item=lines[i].match(listPattern);
          if (!item || item[1].length<om[1].length) break;
          if (item[1].length>om[1].length) continue;
          if (!item[2]) break;
          lines[i]=item[1]+(number++) + '. '+item[4];
        }
      }
      const nextMd = lines.join('\n');
      renderSourceFromMarkdown(nextMd);
      setSourceCaretPosition(idx + 1, nextPrefix.length);
      notifyChange();
      return;
    }
  }

  let plainPaste = false;

  // 从惰性模板读取内容，按白名单重新生成节点。原始样式、事件、外部图片都不挂入当前文档。
  function clipboardBlocks(html) {
    const template=document.createElement('template');
    template.innerHTML=html;
    const blocks=[];
    let run='';
    function flush(force=false) {
      if (force || run.trim()) blocks.push({kind:'p',html:run});
      run='';
    }
    function inline(node) {
      if (node.nodeType===3) return escHtml(node.nodeValue.replace(/[\r\n]+/g,' '));
      if (node.nodeType!==1 || node.matches('style,script,noscript,iframe,svg,object,template,link,img,video,audio,embed,ul,ol')) return '';
      if (node.matches('br')) return ' ';
      let text=Array.from(node.childNodes,inline).join('');
      if (!text) return '';
      const href=node.getAttribute('href');
      if (node.matches('a') && /^https?:\/\/[^\s<>"]+$/i.test(href)) return '<a href="'+escHtml(href)+'">'+text+'</a>';
      if(node.matches('code')) return '<code>'+text+'</code>';
      if(node.matches('b,strong') || node.style.fontWeight==='bold' || parseInt(node.style.fontWeight)>=600) text='<strong>'+text+'</strong>';
      if(node.matches('i,em') || node.style.fontStyle==='italic') text='<em>'+text+'</em>';
      if(node.matches('u') || node.style.textDecorationLine.includes('underline')) text='<u>'+text+'</u>';
      if(node.matches('s,del,strike') || node.style.textDecorationLine.includes('line-through')) text='<s>'+text+'</s>';
      if(node.matches('mark')) text='<mark data-hl="'+(VALID_HL.has(node.dataset.hl)?node.dataset.hl:'yellow')+'">'+text+'</mark>';
      return text;
    }
    function visit(root,depth=0) {
      for (const node of root.childNodes) {
        if (node.nodeType!==1) {run+=inline(node); continue;}
        if (node.matches('ul,ol')) {
          flush();
          for (const li of node.children) {
            if (!li.matches('li')) continue;
            blocks.push({kind:node.localName,html:inline(li),depth,start:node.start||1});
            for (const child of li.children) if (child.matches('ul,ol')) {
              const shell=document.createDocumentFragment();
              shell.append(child.cloneNode(true));
              visit(shell,depth+1);
            }
          }
        } else if (node.matches('p,div,section,article,main,blockquote,h1,h2,h3,pre')) {
          flush();
          visit(node,depth);
          flush();
        } else if (node.matches('br')) flush(true);
        else run+=inline(node);
      }
    }
    visit(template.content);
    flush();
    return blocks;
  }

  function pasteCells(rows,cell) {
    if (!cell) {
      insertBlock(tableElement(rows));
      return;
    }
    const table=cell.closest('table'), r=cell.parentElement.rowIndex,c=cell.cellIndex;
    for (let i=0;i<rows.length;i++) {
      if (r+i===table.rows.length) addRow(table,r+i);
      const row=table.rows[r+i];
      for(let j=0;j<rows[i].length;j++) {
        if(c+j===row.cells.length) addColumn(table,c+j);
        row.cells[c+j].innerHTML=escHtml(rows[i][j])||'<br>';
      }
    }
    focusCell(table.rows[r+rows.length-1].cells[c+rows.at(-1).length-1],true);
  }

  function tabularData(text) {
    // Excel 的带引号字段允许制表符与换行，管道表格中统一显示为空格。
    const rows=[[]];
    let value='', quoted=false;
    for(let i=0;i<text.length;i++) {
      const ch=text[i];
      if (ch==='"' && quoted && text[i+1]==='"') {value+='"'; i++;}
      else if (ch==='"' && (quoted || !value)) quoted=!quoted;
      else if (ch==='\t' || ch==='\n') {
        if (quoted) value+=' ';
        else {
          rows.at(-1).push(value);
          value='';
          if (ch==='\n') rows.push([]);
        }
      } else value+=ch;
    }
    rows.at(-1).push(value);
    return rows;
  }

  function handlePaste(e) {
    const dt = e.clipboardData;
    if (!dt) return;
    const plain=plainPaste;
    plainPaste=false;
    const html=plain?'':dt.getData('text/html');
    const text = dt.getData('text/plain') || '';
    // 纯文本粘贴不触发剪贴板贴图。图文同时存在时优先保留文字。
    if (!plain && !text && dt.items) {
      for (const item of dt.items) {
        if (item.type && item.type.startsWith('image/')) {
          e.preventDefault();
          post({ type: 'pasteImage' });
          return;
        }
      }
    }
    e.preventDefault();
    if (!text && (!html || isSourceMode)) return;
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
    // 单列和末尾空行无法只凭 TSV 判断边界。仅提取表格文本，不挂载外部 HTML。
    let copiedRows=null;
    if (/<table\b/i.test(html)) {
      const template=document.createElement('template');
      template.innerHTML=html;
      const table=template.content.querySelector('table');
      if (table?.rows.length && (table.dataset.qboxRange==='true' || !text) &&
          template.content.textContent.trim()===table.textContent.trim() && !table.querySelector('[rowspan],[colspan],table')) {
        const rows=Array.from(table.rows,r=>Array.from(r.cells,c=>c.textContent.replace(/[\r\n\t]+/g,' ')));
        if (rows.every(row=>row.length)) copiedRows=rows;
      }
    }
    if (selectionGrid()) {
      const start=gridRange.cells[0][0];
      clearRange();
      if (text || copiedRows) {
        pasteCells(copiedRows || (plain?[[text.replace(/[\r\n\t]+/g,' ')]]:tabularData(pasteLines.join('\n').replace(/\n$/,''))),start);
        notifyChange();
      }
      return;
    }
    escapeShell();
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
    const cell=currentCell();
    const points=curPoints;
    if (points && !getSelection().isCollapsed && (points[0].cellRow!=null || points[1].cellRow!=null) &&
        (points[0].line!==points[1].line || points[0].cellRow!==points[1].cellRow || points[0].cellCol!==points[1].cellCol)) return;
    if (copiedRows || (!plain && (text.includes('\t') || (cell && pasteLines.length>1)))) {
      pasteCells(copiedRows || tabularData(pasteLines.join('\n').replace(/\n$/,'')),cell);
      notifyChange();
      return;
    }
    if (html && !/<table\b/i.test(html)) {
      const blocks=clipboardBlocks(html);
      if(blocks.length) {
        if (cell || (blocks.length===1 && blocks[0].kind==='p'))
          document.execCommand('insertHTML',false,blocks.map(b=>b.html).join(' '));
        else replaceVisualSelection(blocks.map(b=>b.html),false,blocks);
        notifyChange();
        return;
      }
    }
    if (!text) return;
    if (cell) {
      document.execCommand('insertText',false,pasteLines.join(' '));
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
    replaceVisualSelection(pasteLines);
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
      if (ed===wysiwyg && !isComposing) {
        if (e.inputType.startsWith('delete') && selectionGrid()) {
          e.preventDefault(); eraseCells(); return;
        }
        if (e.inputType.startsWith('insert')) {
          clearRange();
          if (escapeShell() && e.inputType==='insertParagraph') { e.preventDefault(); return; }
        }
      }
      if (e.inputType === 'historyUndo' || e.inputType === 'historyRedo') {
        e.preventDefault();
        stepHistory(e.inputType === 'historyRedo');
      } else rememberSelection();
    });
    ed.addEventListener('keydown', onKeyDown);
    ed.addEventListener('paste', handlePaste);
    ed.addEventListener('input', e => {
      if (e.target.type === 'checkbox') return;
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
        if (e.inputType && e.inputType.startsWith('delete')) {
          const sel = getSelection();
          const anchor = sel.rangeCount ? sel.anchorNode : null;
          const row = anchor && (anchor.nodeType === Node.ELEMENT_NODE ? anchor : anchor.parentElement)?.closest?.('.todo-item');
          if (row && wysiwyg.contains(row)) repairTodoBody(row);
        }
        if (pendingHighlightColor && e.data && e.inputType === 'insertText') {
          applyPendingHighlightToInsertedText(e.data);
        }
        tryTyporaInlineAndTagTrigger();
      }
      checkTagTriggerAfterInput();
      notifyChange(e.inputType === 'insertText');
    });
    ed.addEventListener('keyup', e => {
      plainPaste=false;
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
    const box=e.target.closest('.inline-img-block');
    if (box) {
      const op=e.target.dataset.img;
      if (op==='pin' || (e.target.matches('img') && e.detail===2)) post({type:'previewImage',src:box.dataset.src});
      else if (op) {
        const width=box.querySelector('img').getBoundingClientRect().width;
        resizeImage(box,op==='fit'?'100%':op==='reset'?null:width*(op==='plus'?1.2:1/1.2));
        notifyChange();
      }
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
  wysiwyg.addEventListener('pointerover',e=>{
    const box=e.target.closest('.inline-img-block');
    if(box)box.classList.toggle('img-small',box.offsetWidth<205 || box.offsetHeight<55);
  });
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
        case 'clip':
          document.body.dataset.clipTop=msg.top;
          document.body.dataset.clipBottom=msg.bottom;
          hideTableTools();
          break;
        case 'setMarkdown': {
          clearRange();
          hideTableTools();
          hideTableTools();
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
