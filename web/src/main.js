import {
  EditorView, keymap, drawSelection, Decoration, WidgetType, ViewPlugin
} from '@codemirror/view';
import { EditorState, StateField, StateEffect, Compartment, EditorSelection } from '@codemirror/state';
import { defaultKeymap, history, historyKeymap, indentWithTab } from '@codemirror/commands';
import {
  foldEffect, unfoldEffect, foldedRanges, foldService, foldGutter, codeFolding
} from '@codemirror/language';
import { search, searchKeymap, SearchQuery, setSearchQuery, findNext, findPrevious, replaceNext, replaceAll, closeSearchPanel } from '@codemirror/search';

// 查找面板的中文化：@codemirror/search 用 phrase() 取按钮文字
const SEARCH_PHRASES = {
  'Find': '查找',
  'Replace': '替换',
  'next': '下一个',
  'previous': '上一个',
  'all': '全选',
  'match case': '区分大小写',
  'regexp': '正则',
  'by word': '全词',
  'replace': '替换',
  'replace all': '全部替换',
  'close': '关闭',
  'Go to line': '跳到行',
  'go': '确定',
  'current match': '当前匹配',
  'on line': '在第',
  'replaced match on line $': '已替换第 $ 行',
  'replaced $ matches': '已替换 $ 处'
};

// ---------------------------------------------------------------- 设置

const DEFAULT_SETTINGS = {
  fontFamily: '"Microsoft YaHei UI", "Microsoft YaHei", "Segoe UI", sans-serif',
  fontSize: 14.67,      // 11pt
  lineHeight: 26.0,
  background: '#F2F2F0',
  foreground: '#333333',
  rainbow: true,
  zebra: false,
  contentMaxWidth: true
};

let settings = Object.assign({}, DEFAULT_SETTINGS);
let zoom = 1.0;
let dirty = false;
let view = null;
let customFontReady = false;     // 自定义字体文件（@font-face）是否已加载成功
let customFontUrl = '';          // 正在加载/已加载的那个 URL（带版本号，换字体就变）
let customFontLoading = false;

// 多标签：每个标签一份 EditorState，切换只是 setState，不重读文件
let states = new Map();      // id -> EditorState
let tabLoads = new Map();    // id -> { meta, parts }
let scrolls = new Map();     // id -> 切走时的滚动快照
let activeId = 0;
let lb = null;               // 图片放大浮层（body 层，不吃正文缩放）
let switching = false;       // setState 期间不当作“用户改了内容”

const themeComp = new Compartment();
const rainbowComp = new Compartment();

// ---------------------------------------------------------------- 与宿主通信

function post(msg) {
  if (window.chrome && window.chrome.webview) {
    window.chrome.webview.postMessage(msg);
  }
}

// 敲字时的「尾巴信号」：停手 250ms 才发一条，宿主据此把未命名笔记自动存盘。
// 不用每次都发——那样一秒能刷十几条消息，白占日志和 IO。
let touchTimer = 0;
function bumpTouch() {
  if (touchTimer) clearTimeout(touchTimer);
  touchTimer = setTimeout(function () {
    touchTimer = 0;
    post({ type: 'touch', id: activeId });
  }, 250);
}

// ---------------------------------------------------------------- 图片渲染
// ![[图片.png]] / ![[图片.png|640]] / ![[图片.png|640x480]] / ![](相对路径.png)

// 图片兜底：URL 取不到时，宿主直接读文件回传内联数据
const imgCache = new Map();
const pendingImgs = new Map();
// 已经向宿主要过的图，别重复要（和预取撞车时只发一次）
const requestedImgs = new Set();
// 刚粘贴的图片：dataURL 已经在内存里，直接拿来显示，不必等磁盘读回来
const pasteQueue = [];
// 最后点开的那张图所在的行起点；空选区按 Ctrl+C 时用它把图片引用放进剪贴板
let lastImgLine = -1;
// 大图预览里可以左右翻：这篇笔记的全部图片，以及当前看到第几张
let lbList = [];
let lbIdx = 0;

const IMG_RE = /!\[\[([^\]|]+?)(?:\|([^\]]*))?\]\]|!\[[^\]]*\]\(([^)\s]+)(?:\s+"[^"]*")?\)/g;

const VIDEO_EXT_RE = /\.(mp4|mov|m4v|webm|avi|mkv|mpg|mpeg|ts)$/i;
function isVideoRef(rel) { return VIDEO_EXT_RE.test(rel || ''); }

function resolveSrc(p) {
  if (/^(https?:|data:|blob:)/i.test(p)) return p;
  p = p.replace(/\\/g, '/').replace(/^\.?\//, '');
  const parts = p.split('/').map(function (s) { return encodeURIComponent(s); });
  return (window.__baseUrl || '') + parts.join('/');
}

/// 造一个能显示的元素：视频走附件 URL 流式播放，图片走 base64 预取 / 缓存。
function makeMediaEl(it) {
  if (it.kind === 'video') {
    const vid = document.createElement('video');
    vid.controls = true;
    vid.preload = 'metadata';
    vid.playsInline = true;
    vid.draggable = false;
    vid.src = it.src;
    vid.addEventListener('error', function () {
      const ph = document.createElement('div');
      ph.className = 'cm-image-missing';
      ph.textContent = '[视频未找到] ' + decodeURIComponent(it.src);
      vid.replaceWith(ph);
    });
    return vid;
  }

  const img = document.createElement('img');
  // 不设 loading=lazy：编辑器本身只渲染视口附近的块，再懒加载等于白白多等一拍
  img.draggable = false;
  img.alt = decodeURIComponent(it.src);
  img.dataset.rel = it.rel;    // 点开放大时用来在这篇笔记的图片序列里定位
  img.addEventListener('load', function () { pasteSay('imgLoad ' + it.rel); });
  const cached = imgCache.get(it.rel);
  if (cached) {
    img.src = cached;
  } else {
    // 先挂上，等宿主把 dataURL 回来时就填给它（预取在路上时也能接住）
    // 同一张图可能被好几行引用，所以这里存一个列表，别只记最后一个
    let arr = pendingImgs.get(it.rel);
    if (arr) {
      arr.push(img);
    } else {
      pendingImgs.set(it.rel, [img]);
    }
    if (!requestedImgs.has(it.rel)) {
      requestedImgs.add(it.rel);
      post({ type: 'needImage', path: it.rel });
    }
  }
  img.addEventListener('error', function () {
    const el = this;
    // 第一次失败：请宿主直接读磁盘文件、用内联数据兜底
    if (!el.dataset.fallback) {
      el.dataset.fallback = '1';
      const c2 = imgCache.get(it.rel);
      if (c2) { el.src = c2; return; }
      let a2 = pendingImgs.get(it.rel);
      if (a2) a2.push(el); else pendingImgs.set(it.rel, [el]);
      requestedImgs.add(it.rel);
      post({ type: 'needImage', path: it.rel });
      return;
    }
    // 兜底也失败，才显示未找到
    const ph = document.createElement('div');
    ph.className = 'cm-image-missing';
    ph.textContent = '[图片未找到] ' + decodeURIComponent(it.src);
    el.replaceWith(ph);
  });
  return img;
}

class GalleryWidget extends WidgetType {
  constructor(items, lineFrom, compact) {
    super();
    this.items = items;        // [{src, rel, w, h}]
    this.lineFrom = lineFrom;  // 该行起点，点击图片时把光标送进去
    this.compact = !!compact;  // 图片多的笔记：单张也按缩略图显示
  }
  eq(other) {
    if (other.lineFrom !== this.lineFrom) return false;
    if (!!other.compact !== this.compact) return false;
    if (other.items.length !== this.items.length) return false;
    for (let i = 0; i < this.items.length; i++) {
      const a = this.items[i], b = other.items[i];
      if (a.src !== b.src || a.rel !== b.rel || a.w !== b.w || a.h !== b.h || a.kind !== b.kind) return false;
    }
    return true;
  }
  get estimatedHeight() { return this.compact ? 200 : 260; }
  toDOM() {
    const wrap = document.createElement('div');
    wrap.className = 'cm-image-wrap' + (this.compact ? ' cm-img-compact' : '');
    const lineFrom = this.lineFrom;
    const its = this.items;
    wrap.dataset.lineFrom = String(lineFrom);

    // 图片块固定留在原位。点开这一行时只是把源码重新露出来，图片不藏、不动，
    // 否则一藏整段就往上缩，鼠标原地再一点就点到下一张图，来回翻。

    // 点图片 = 把光标放进这一行，源码立刻露出来，方便改宽度。
    // 注意要在 click（按下再抬起）之后才动手：如果一按下就把这块藏起来，
    // 浏览器剩下的按下/拖拽序列会被打断，画面可能整块冻住不重画。
    wrap.addEventListener('mousedown', function (e) {
      // 视频控件自己要接收按下动作，别拦
      if (e.target && e.target.closest && e.target.closest('video')) return;
      e.preventDefault();
    });
    wrap.addEventListener('click', function (e) {
      e.preventDefault();
      // 视频播放器控件不劫持：点播放 / 进度条都交给原生控件
      if (e.target && e.target.closest && e.target.closest('video')) return;
      // 点在图身上是「看大图」，点块的空白处把整行源码选中，
      // 这样按一下 Delete / 退格就是整行连图一起删，不会删一半留一行残字。
      const t = e.target;
      if (t && t.tagName === 'IMG' && t.src) {
        // 记住「最后点的这张图」：空选区按 Ctrl+C 时把它的引用行放进剪贴板，
        // 否则浏览器复制的是空内容，剪贴板里还是上一段旧文字。
        lastImgLine = lineFrom;
        openPreview(t.src, t.dataset.rel);
        return;
      }
      if (view) {
        const line = view.state.doc.lineAt(lineFrom);
        view.dispatch({ selection: { anchor: line.from, head: line.to } });
        view.focus();
      }
    });
    // 右上角删除按钮：一次删掉整行源码（含换行），不留空行、不留半截引用
    const del = document.createElement('div');
    del.className = 'cm-image-del';
    del.textContent = '×';
    del.title = '删除这张图片（源码行一起删掉）';
    del.addEventListener('mousedown', function (e) { e.preventDefault(); e.stopPropagation(); });
    del.addEventListener('click', function (e) {
      e.preventDefault();
      e.stopPropagation();
      if (!view) return;
      const line = view.state.doc.lineAt(lineFrom);
      const to = line.to < view.state.doc.length ? line.to + 1 : line.to;
      view.dispatch({
        changes: { from: line.from, to: to, insert: '' },
        selection: { anchor: Math.min(line.from, view.state.doc.length) }
      });
      view.focus();
    });
    wrap.appendChild(del);
    // 复制按钮：复制的是图片本体，粘到微信/Word 里就是一张图（不是 ![[…]] 这行字）
    const cp = document.createElement('div');
    cp.className = 'cm-image-copy';
    cp.textContent = '复制';
    cp.title = '复制这张图片到剪贴板';
    if (its[0] && its[0].kind === 'video') cp.style.display = 'none';
    cp.addEventListener('mousedown', function (e) { e.preventDefault(); e.stopPropagation(); });
    cp.addEventListener('click', function (e) {
      e.preventDefault();
      e.stopPropagation();
      if (its[0]) post({ type: 'copyImage', path: its[0].rel });
    });
    wrap.appendChild(cp);
    // 另存为按钮：把附件原文件复制到用户挑的目录（保留原始像素，不重编码）
    const sv = document.createElement('div');
    sv.className = 'cm-image-save';
    sv.textContent = '另存为';
    sv.title = '把这张图片另存到电脑里';
    sv.addEventListener('mousedown', function (e) { e.preventDefault(); e.stopPropagation(); });
    sv.addEventListener('click', function (e) {
      e.preventDefault();
      e.stopPropagation();
      if (its[0]) post({ type: 'saveImage', path: its[0].rel });
    });
    wrap.appendChild(sv);
    // 图片默认可以被拖拽，一按下去浏览器就进入拖拽状态、原图被"拿起"，
    // 表现就是点一下图片从画面里消失。这里彻底禁掉。
    wrap.addEventListener('dragstart', function (e) { e.preventDefault(); });

    for (const it of this.items) {
      wrap.appendChild(makeMediaEl(it));
    }
    return wrap;
  }
  // 事件全部由上面的 mousedown 自己处理，不再交给编辑器（否则它会把光标挪到相邻行，
  // 出现「点一下变文字、随后又弹回图片」的来回跳）
  ignoreEvent() { return true; }
}

// ---------------------------------------------------------------- 图片多的笔记：缩略图网格
// 一篇笔记里图超过 5 张时，连续的多张图不再一张占一屏，而是并成 3 列缩略图，
// 纵向长度直接缩到三分之一。点任意一张仍然是大图预览。

class ImageGridWidget extends WidgetType {
  constructor(items, lineFrom, from, to) {
    super();
    this.items = items;     // [{src, rel, kind, lineFrom}]
    this.lineFrom = lineFrom;
    this.from = from;       // 这一组在文档里的整段范围（点空白处整段选中）
    this.to = to;
  }
  eq(other) {
    if (other.from !== this.from || other.to !== this.to) return false;
    if (other.items.length !== this.items.length) return false;
    for (let i = 0; i < this.items.length; i++) {
      const a = this.items[i], b = other.items[i];
      if (a.src !== b.src || a.rel !== b.rel || a.kind !== b.kind || a.lineFrom !== b.lineFrom) return false;
    }
    return true;
  }
  get estimatedHeight() { return 40 + Math.ceil(this.items.length / this.cols) * 170; }
  get cols() { return Math.min(3, this.items.length); }
  toDOM() {
    const wrap = document.createElement('div');
    wrap.className = 'cm-image-wrap cm-img-grid';
    // 只有两张时就摆两列，别在右边留一条空白
    wrap.style.gridTemplateColumns = 'repeat(' + this.cols + ', minmax(0, 1fr))';
    const from = this.from, to = this.to;
    wrap.dataset.from = String(from);
    wrap.dataset.to = String(to);
    wrap.dataset.lineFrom = String(from);

    wrap.addEventListener('mousedown', function (e) {
      // 视频控件自己要接收按下动作，别拦
      if (e.target && e.target.closest && e.target.closest('video')) return;
      e.preventDefault();
    });
    wrap.addEventListener('dragstart', function (e) { e.preventDefault(); });
    wrap.addEventListener('click', function (e) {
      e.preventDefault();
      if (e.target && e.target.closest && e.target.closest('video')) return;
      if (e.target && e.target.closest && e.target.closest('.cm-img-tools')) return;
      const t = e.target;
      if (t && t.tagName === 'IMG' && t.src) {
        const lf = parseInt(t.dataset.lineFrom || '', 10);
        lastImgLine = isFinite(lf) ? lf : from;
        openPreview(t.src, t.dataset.rel);
        return;
      }
      if (view) {
        view.dispatch({ selection: { anchor: from, head: to } });
        view.focus();
      }
    });

    for (const it of this.items) {
      const cell = document.createElement('div');
      cell.className = 'cm-img-cell';

      const el = makeMediaEl(it);
      if (el.tagName === 'IMG') el.dataset.lineFrom = String(it.lineFrom);
      cell.appendChild(el);

      const tools = document.createElement('div');
      tools.className = 'cm-img-tools';

      if (it.kind !== 'video') {
        const cp = document.createElement('div');
        cp.className = 'cm-tool-copy';
        cp.textContent = '复';
        cp.title = '复制这张图片';
        cp.addEventListener('mousedown', function (e) { e.preventDefault(); e.stopPropagation(); });
        cp.addEventListener('click', function (e) {
          e.preventDefault();
          e.stopPropagation();
          post({ type: 'copyImage', path: it.rel });
        });
        tools.appendChild(cp);
      }

      const sv = document.createElement('div');
      sv.className = 'cm-tool-save';
      sv.textContent = '存';
      sv.title = '把这张另存到电脑里';
      sv.addEventListener('mousedown', function (e) { e.preventDefault(); e.stopPropagation(); });
      sv.addEventListener('click', function (e) {
        e.preventDefault();
        e.stopPropagation();
        post({ type: 'saveImage', path: it.rel });
      });
      tools.appendChild(sv);

      // 删这一张 = 删掉它所在的源码行（连换行一起，不留空行）
      const dl = document.createElement('div');
      dl.className = 'cm-tool-del';
      dl.textContent = '×';
      dl.title = '删除这张图片（源码行一起删掉）';
      dl.addEventListener('mousedown', function (e) { e.preventDefault(); e.stopPropagation(); });
      dl.addEventListener('click', function (e) {
        e.preventDefault();
        e.stopPropagation();
        if (!view) return;
        const line = view.state.doc.lineAt(Math.min(it.lineFrom, view.state.doc.length));
        const stop = line.to < view.state.doc.length ? line.to + 1 : line.to;
        view.dispatch({
          changes: { from: line.from, to: stop, insert: '' },
          selection: { anchor: Math.min(line.from, view.state.doc.length) }
        });
        view.focus();
      });
      tools.appendChild(dl);

      cell.appendChild(tools);
      wrap.appendChild(cell);
    }
    return wrap;
  }
  ignoreEvent() { return true; }
}

// ---------------------------------------------------------------- 图片放大预览
// 笔记里的图按原图像素显示，小截图看着就小。点一下弹到浮层里放大看，
// 浮层挂在 body 上，不吃正文整体的 transform: scale。

function ensureLightbox() {
  if (lb) return lb;
  const el = document.getElementById('lightbox');
  const img = document.getElementById('lb-img');
  if (!el || !img) return null;

  lb = { el: el, img: img, scale: 1, fit: 1, x: 0, y: 0, open: false };

  lb.apply = function () {
    img.style.transform = 'translate(' + lb.x + 'px,' + lb.y + 'px) scale(' + lb.scale + ')';
  };

  el.addEventListener('wheel', function (e) {
    if (!lb.open) return;
    e.preventDefault();
    e.stopPropagation();
    const k = e.deltaY < 0 ? 1.16 : 1 / 1.16;
    lb.scale = Math.min(8, Math.max(0.15, lb.scale * k));
    lb.apply();
  }, { passive: false });

  let drag = null;
  el.addEventListener('mousedown', function (e) {
    if (!lb.open || e.target !== img) return;
    e.preventDefault();
    drag = { x: e.clientX, y: e.clientY, bx: lb.x, by: lb.y };
    el.style.cursor = 'grabbing';
  });
  window.addEventListener('mousemove', function (e) {
    if (!drag) return;
    lb.x = drag.bx + (e.clientX - drag.x);
    lb.y = drag.by + (e.clientY - drag.y);
    lb.apply();
  });
  window.addEventListener('mouseup', function () {
    if (!drag) return;
    drag = null;
    el.style.cursor = 'grab';
  });

  // 双击：适应窗口 / 原始 100% 之间来回切
  img.addEventListener('dblclick', function (e) {
    e.stopPropagation();
    if (Math.abs(lb.scale - lb.fit) > 0.02) {
      fitPreview();
    } else {
      lb.scale = 1;
      lb.x = 0;
      lb.y = 0;
      lb.apply();
    }
  });

  el.addEventListener('click', function (e) {
    if (e.target === el) closePreview();
  });

  // 左右箭头：翻这篇笔记里的上一张 / 下一张
  var btnPrev = document.getElementById('lb-prev');
  var btnNext = document.getElementById('lb-next');
  if (btnPrev) {
    btnPrev.addEventListener('click', function (e) {
      e.stopPropagation();
      previewGo(lbIdx - 1);
    });
  }
  if (btnNext) {
    btnNext.addEventListener('click', function (e) {
      e.stopPropagation();
      previewGo(lbIdx + 1);
    });
  }

  window.addEventListener('keydown', function (e) {
    if (!lb.open) return;
    if (e.key === 'Escape') {
      e.stopPropagation();
      closePreview();
      return;
    }
    if (e.key === 'ArrowLeft') {
      e.preventDefault();
      e.stopPropagation();
      previewGo(lbIdx - 1);
      return;
    }
    if (e.key === 'ArrowRight') {
      e.preventDefault();
      e.stopPropagation();
      previewGo(lbIdx + 1);
    }
  }, true);

  return lb;
}

function fitPreview() {
  const w = lb.img.naturalWidth || 1;
  const h = lb.img.naturalHeight || 1;
  const vw = window.innerWidth * 0.94;
  const vh = window.innerHeight * 0.84;
  // 适应窗口：大图缩到装得下，小图放大到填满（最多 4 倍，再多就是糊的色块了）
  const s = Math.min(4, Math.min(vw / w, vh / h));
  lb.fit = s;
  lb.scale = s;
  lb.x = 0;
  lb.y = 0;
  lb.apply();
}

/// 扫出这篇笔记里所有图片（视频不算）的引用，按正文顺序排好，放大时用来左右翻。
function buildPreviewList(rel) {
  lbList = [];
  if (!rel || !view) return 0;

  try {
    const rows = scanRows(view.state.doc);
    for (const r of rows) {
      for (const it of r.items) {
        if (it.kind !== 'video') lbList.push(it.rel);
      }
    }
  } catch (e) {
    lbList = [];
  }

  // 只有一张就没得翻，直接当作单图预览
  if (lbList.length < 2) {
    lbList = [];
    return 0;
  }

  const i = lbList.indexOf(rel);
  return i < 0 ? 0 : i;
}

/// 显示序列里的第 i 张，首尾能绕回去。
function previewGo(i) {
  if (!lb || !lbList.length) return;

  lbIdx = ((i % lbList.length) + lbList.length) % lbList.length;

  const rel = lbList[lbIdx];
  const cnt = document.getElementById('lb-count');
  if (cnt) cnt.textContent = (lbIdx + 1) + ' / ' + lbList.length;

  lb.x = 0;
  lb.y = 0;
  lb.apply();

  lb.img.onload = function () { if (lb && lb.open) fitPreview(); };
  // 直出失败先不处理：宿主会用内联数据兜底，回来后重新触发 load
  lb.img.onerror = function () { };

  // 先把这张预览图从所有「等数据」队列里摘掉：翻得快时上一张的 base64 回来
  // 会把当前这张覆盖成上一张，看着就是翻错图
  pendingImgs.forEach(function (list) {
    const k = list.indexOf(lb.img);
    if (k >= 0) list.splice(k, 1);
  });

  const cached = imgCache.get(rel);
  if (cached) {
    lb.img.src = cached;
    if (lb.img.complete && lb.img.naturalWidth) fitPreview();
    return;
  }

  // 先用附件地址顶着：虚拟主机能直出就直接出图
  lb.img.src = resolveSrc(rel);
  if (lb.img.complete && lb.img.naturalWidth) fitPreview();

  // 同时挂进待收列表，宿主回 base64 后会自动替换 src
  const arr = pendingImgs.get(rel);
  if (arr) {
    if (arr.indexOf(lb.img) < 0) arr.push(lb.img);
  } else {
    pendingImgs.set(rel, [lb.img]);
  }
  if (!requestedImgs.has(rel)) {
    requestedImgs.add(rel);
    post({ type: 'needImage', path: rel });
  }
}

function openPreview(src, rel) {
  const L = ensureLightbox();
  if (!L || !src) return;
  L.el.hidden = false;
  L.open = true;
  // 把焦点从编辑器挪走，免得看大图时按到的键还在往正文里打字
  if (view) view.contentDOM.blur();

  const idx = buildPreviewList(rel);
  const multi = lbList.length > 1;
  L.el.classList.toggle('single', !multi);

  if (multi) {
    lbIdx = idx;
    previewGo(lbIdx);
    return;
  }

  L.x = 0;
  L.y = 0;
  L.img.onload = function () { if (lb && lb.open) fitPreview(); };
  L.img.src = src;
  if (L.img.complete && L.img.naturalWidth) fitPreview();
  L.apply();
}

function closePreview() {
  if (!lb) return;
  lb.open = false;
  lb.el.hidden = true;
  lb.img.removeAttribute('src');
  if (view) view.focus();
}

/// 解析一行里的图片引用：不再要求「引用必须在行首」。
/// 粘贴时最常见的两种脏情况——引用前有字、引用后粘着字——都要认。
/// 返回 { items, rest, onlyRefs, before };items 的 s/e 是行内绝对偏移。
function parseImageLine(text) {
  if (text.indexOf('![') < 0) return null;

  IMG_RE.lastIndex = 0;
  const items = [];
  const gaps = [];
  let m;
  let lastEnd = 0;

  while ((m = IMG_RE.exec(text)) !== null) {
    const rawPath = (m[1] || m[3] || '').trim();
    if (!rawPath) continue;                    // 空路径当普通文字留着

    let w = 0, h = 0;
    if (m[2]) {
      const sm = /^\s*(\d+)(?:\s*x\s*(\d+))?\s*$/i.exec(m[2]);
      if (sm) {
        w = parseInt(sm[1], 10) || 0;
        h = sm[2] ? (parseInt(sm[2], 10) || 0) : 0;
      }
    }
    gaps.push(text.slice(lastEnd, m.index));
    lastEnd = m.index + m[0].length;
    items.push({
      src: resolveSrc(rawPath),
      rel: rawPath.replace(/^\.?\//, ''),
      kind: isVideoRef(rawPath) ? 'video' : 'image',
      w: w,
      h: h,
      s: m.index,
      e: lastEnd
    });
  }

  if (items.length === 0) return null;
  gaps.push(text.slice(lastEnd));
  const others = gaps.join('');
  return {
    items: items,
    rest: others.trim(),
    onlyRefs: others.trim() === '',
    before: text.slice(0, items[0].s)
  };
}

/// 扫出所有含图片引用的行。开销与行数线性相关，只在文档改动涉及图片语法时才重跑。
function scanRows(doc) {
  const rows = [];
  for (let n = 1; n <= doc.lines; n++) {
    const line = doc.line(n);
    if (line.text.indexOf('![') < 0) continue;

    const parsed = parseImageLine(line.text);
    if (!parsed) continue;

    rows.push({
      from: line.from,
      to: line.to,
      indent: line.text.length - line.text.trimStart().length,
      items: parsed.items,
      rest: parsed.rest,
      onlyRefs: parsed.onlyRefs,
      before: parsed.before
    });
  }
  return rows;
}

/// 按当前光标位置决定哪些图片行要显示成图片。
/// 引用在行首：图片块放在行前（源码行被压平，所以就是原位）。
/// 引用前面有文字（粘贴最容易粘成这样）：图片块放到行尾，显示在那句文字下面，
/// 免得图片凭空跑到句子上面去。
/// 一篇笔记里图片超过这么多张，就改成缩略图网格排列，免得一路滚到底。
const IMG_GRID_THRESHOLD = 5;

function buildFrom(rows, state) {
  const ranges = [];

  let total = 0;
  for (const r of rows) {
    for (const it of r.items) if (it.kind !== 'video') total++;
  }
  const compact = total > IMG_GRID_THRESHOLD;

  // 先分组：紧挨着的、整行只有引用的图片行并成一组，交给网格一次画完
  const groups = [];
  for (const r of rows) {
    const ln = state.doc.lineAt(r.from).number;
    const g = groups[groups.length - 1];
    const canMerge = compact && g && g.onlyRefs && r.onlyRefs &&
      (g.before || '').trim() === '' && (g.rest || '') === '' && g.lastLine === ln - 1;
    if (canMerge) {
      for (const it of r.items) {
        g.items.push(Object.assign({}, it, { lineFrom: r.from + r.indent }));
      }
      g.to = r.to;
      g.lastLine = ln;
      continue;
    }
    groups.push({
      from: r.from,
      to: r.to,
      indent: r.indent,
      items: r.items.map(function (it) { return Object.assign({}, it, { lineFrom: r.from + r.indent }); }),
      rest: r.rest,
      onlyRefs: r.onlyRefs,
      before: r.before,
      lastLine: ln
    });
  }

  for (const g of groups) {
    // 多张图挤在一块：做成缩略图网格（整段源码被替换成一个块）
    if (compact && g.items.length > 1) {
      ranges.push(Decoration.replace({
        widget: new ImageGridWidget(g.items, g.from + g.indent, g.from, g.to),
        block: true
      }).range(g.from, g.to));
      continue;
    }

    const leadText = (g.before || '').trim() !== '';
    ranges.push(Decoration.widget({
      widget: new GalleryWidget(g.items, g.from + g.indent, compact),
      block: true,
      side: leadText ? 1 : -1
    }).range(leadText ? g.to : g.from));

    if (g.onlyRefs) {
      // 整行只有引用：连行带路径一起压平，只留图片
      ranges.push(Decoration.line({ class: 'cm-img-src' }).range(g.from));
    } else {
      // 前后还有文字：只藏掉引用本身，文字照常显示
      for (const it of g.items) {
        ranges.push(Decoration.replace({}).range(g.from + it.s, g.from + it.e));
      }
    }
  }

  return Decoration.set(ranges, true);
}

function mapRows(rows, changes) {
  const out = [];
  for (const r of rows) {
    const from = changes.mapPos(r.from, 1);
    const to = changes.mapPos(r.to, -1);
    if (to <= from) continue;          // 整行被删掉了
    out.push({
      from: from, to: to, indent: r.indent, items: r.items,
      rest: r.rest, onlyRefs: r.onlyRefs, before: r.before
    });
  }
  return out;
}

const imageField = StateField.define({
  create(state) {
    const rows = scanRows(state.doc);
    return { rows: rows, decos: buildFrom(rows, state) };
  },
  update(val, tr) {
    const prevLine = tr.startState.doc.lineAt(tr.startState.selection.main.head).number;
    const newLine = tr.state.doc.lineAt(tr.state.selection.main.head).number;
    const lineChanged = prevLine !== newLine;

    if (!tr.docChanged) {
      // 纯光标移动：只有跨行才需要重画，且不必重扫全文
      if (!lineChanged) return val;
      return { rows: val.rows, decos: buildFrom(val.rows, tr.state) };
    }

    // 改动的行里是否出现图片引用，是决定要不要重扫的唯一条件
    let need = false;
    tr.changes.iterChangedRanges(function (fA, tA, fB, tB) {
      if (need) return;
      const lineA = tr.startState.doc.lineAt(Math.min(fA, tr.startState.doc.length));
      const lineB = tr.state.doc.lineAt(Math.min(fB, tr.state.doc.length));
      if (lineA.text.indexOf('![') >= 0 || lineB.text.indexOf('![') >= 0) need = true;
    });

    if (need) {
      const rows = scanRows(tr.state.doc);
      return { rows: rows, decos: buildFrom(rows, tr.state) };
    }

    // 没碰到图片语法：行位置随改动平移即可
    const rows = mapRows(val.rows, tr.changes);
    if (lineChanged) return { rows: rows, decos: buildFrom(rows, tr.state) };
    return { rows: rows, decos: val.decos.map(tr.changes) };
  },
  provide: function (f) { return EditorView.decorations.from(f, function (v) { return v.decos; }); }
});

// ---------------------------------------------------------------- 行尾打钩
// 鼠标停在哪一行，那一行右侧就冒出一个圆圈勾；点一下在行尾写个「√」，再点一下去掉。
// 「√」是正经正文，跟着文件走，不额外存状态。

const TICK = '✅';
// 认的勾：新版是 ✅，老版本写进去的 √ / ✓ 也照旧能取消
const TICK_RE = /(✅|√|✓)\s*$/;

const setTickHoverEffect = StateEffect.define();

function lineEndsWithTick(line) {
  return TICK_RE.test(line.text);
}

class TickWidget extends WidgetType {
  constructor(to, marked) {
    super();
    this.to = to;
    this.marked = marked;
  }
  eq(o) { return o.to === this.to && o.marked === this.marked; }
  toDOM() {
    const b = document.createElement('button');
    b.className = 'cm-tick' + (this.marked ? ' on' : '');
    b.type = 'button';
    b.title = this.marked ? '取消打钩' : '打钩';
    b.textContent = '✓';
    const to = this.to;
    b.addEventListener('mousedown', function (e) { e.preventDefault(); e.stopPropagation(); });
    b.addEventListener('click', function (e) {
      e.preventDefault();
      e.stopPropagation();
      toggleTickAtLineEnd(to);
    });
    return b;
  }
  ignoreEvent() { return true; }
}

function toggleTickAtLineEnd(pos) {
  if (!view) return;
  const line = view.state.doc.lineAt(pos);
  const text = line.text;
  const m = TICK_RE.exec(text);
  if (m) {
    view.dispatch({ changes: { from: line.from + m.index, to: line.to, insert: '' } });
    return;
  }
  const at = line.from + text.replace(/\s+$/, '').length;
  view.dispatch({ changes: { from: at, insert: TICK } });
}

const tickField = StateField.define({
  create(state) { return buildTickDecos(state, 0); },
  update(val, tr) {
    let hover = val.hover;
    for (const e of tr.effects) {
      if (e.is(setTickHoverEffect)) hover = e.value | 0;
    }
    if (!tr.docChanged && hover === val.hover) return val;
    return buildTickDecos(tr.state, hover);
  },
  provide: function (f) { return EditorView.decorations.from(f, function (v) { return v.decos; }); }
});

function buildTickDecos(state, hoverLine) {
  const ranges = [];
  const doc = state.doc;

  // 行尾的勾：✅ 收一点字号好跟正文平齐；老版本的 √ / ✓ 染绿
  for (let n = 1; n <= doc.lines; n++) {
    const line = doc.line(n);
    if (line.text.indexOf('✅') < 0 && line.text.indexOf('√') < 0 && line.text.indexOf('✓') < 0) continue;
    const m = /(✅|√|✓)\s*$/.exec(line.text);
    if (!m) continue;
    const from = line.from + m.index;
    const cls = m[1] === TICK ? 'cm-tick-emoji' : 'cm-tick-mark';
    ranges.push(Decoration.mark({ class: cls }).range(from, from + 1));
  }

  // 鼠标停的那一行才给圆圈勾（图片行、空行不给）
  if (hoverLine >= 1 && hoverLine <= doc.lines) {
    const line = doc.line(hoverLine);
    if (line.text.trim() !== '' && line.text.indexOf('![') < 0) {
      ranges.push(Decoration.widget({
        widget: new TickWidget(line.to, lineEndsWithTick(line)),
        side: 1
      }).range(line.to));
    }
  }

  return { hover: hoverLine, decos: Decoration.set(ranges, true) };
}

const tickHoverExt = EditorView.domEventHandlers({
  mousemove: function (e, v) {
    const pos = v.posAtCoords({ x: e.clientX, y: e.clientY });
    if (pos == null) return false;
    const n = v.state.doc.lineAt(pos).number;
    if (v.state.field(tickField).hover !== n) v.dispatch({ effects: setTickHoverEffect.of(n) });
    return false;
  },
  mouseleave: function (e, v) {
    if (v.state.field(tickField).hover) v.dispatch({ effects: setTickHoverEffect.of(0) });
    return false;
  }
});

// ---------------------------------------------------------------- 荧光笔标记
// 旧版 MemoPad 的「标记」：选中一段文字，右键从五色里挑一种，铺一层半透明底色。
// 底色用 Decoration.mark 压在文字下面，不改正文、不抢彩虹的文字颜色。
// 标记跟着编辑走位，落地时写同名的 .marks.json 侧车。

const setMarksEffect = StateEffect.define();

const markField = StateField.define({
  create() { return Decoration.none; },
  update(deco, tr) {
    deco = deco.map(tr.changes);
    for (const e of tr.effects) {
      if (e.is(setMarksEffect)) return e.value;
    }
    return deco;
  },
  provide: function (f) { return EditorView.decorations.from(f); }
});

/// 把 [{"s":起点,"l":长度,"c":颜色}] 变成装饰集。旧侧车里偶尔有重叠段，排序时丢掉后一段。
function buildMarkDecos(list, docLen) {
  const items = [];
  for (const m of list || []) {
    const from = Math.max(0, Math.min(docLen, m.s | 0));
    const to = Math.max(0, Math.min(docLen, from + (m.l | 0)));
    if (to <= from) continue;
    items.push({ from: from, to: to, c: Math.min(4, Math.max(0, m.c | 0)) });
  }
  items.sort(function (a, b) { return a.from - b.from || b.to - a.to; });

  const ranges = [];
  let lastTo = -1;
  for (const it of items) {
    if (it.from < lastTo) continue;      // 与上一段重叠，跳过
    ranges.push(Decoration.mark({ class: 'mk' + it.c }).range(it.from, it.to));
    lastTo = it.to;
  }
  return Decoration.set(ranges, true);
}

/// 当前所有标记，准备发给宿主落盘
function readMarks() {
  const out = [];
  if (!view) return out;
  const set = view.state.field(markField);
  set.between(0, view.state.doc.length, function (from, to, val) {
    const cls = String((val.spec && val.spec.class) || '');
    if (cls.indexOf('mk') === 0) {
      out.push({ s: from, l: to - from, c: parseInt(cls.slice(2), 10) || 0 });
    }
  });
  return out;
}

function persistMarks() {
  if (!view) return;
  post({ type: 'marks', id: activeId, marks: readMarks() });
}

/// 给当前选区涂一种颜色（先把这段上原有的标记清掉，避免两层叠在一起发脏）
function applyMarkSelection(color) {
  if (!view) return;
  const sel = view.state.selection.main;
  if (sel.empty) return;
  const deco = view.state.field(markField);
  const ranges = [];
  deco.between(0, view.state.doc.length, function (from, to, val) {
    if (to <= sel.from || from >= sel.to) ranges.push(val.range(from, to));
  });
  ranges.push(Decoration.mark({ class: 'mk' + color }).range(sel.from, sel.to));
  view.dispatch({ effects: setMarksEffect.of(Decoration.set(ranges, true)) });
  persistMarks();
}

/// 清掉当前选区里的标记
function clearMarkSelection() {
  if (!view) return;
  const sel = view.state.selection.main;
  if (sel.empty) return;
  const deco = view.state.field(markField);
  const ranges = [];
  deco.between(0, view.state.doc.length, function (from, to, val) {
    if (to <= sel.from || from >= sel.to) ranges.push(val.range(from, to));
  });
  view.dispatch({ effects: setMarksEffect.of(Decoration.set(ranges, true)) });
  persistMarks();
}

function clearAllMarks() {
  if (!view) return;
  view.dispatch({ effects: setMarksEffect.of(Decoration.none) });
  persistMarks();
}

// ---------------------------------------------------------------- 右键菜单
// 选了文字右键弹「标记 + 五色」，没选就放行系统菜单（留着正常的复制/粘贴）。
// 菜单是 HTML 画的：色块能并排，比 WinForms 菜单项一行一个更省地方。

function markMenu() { return document.getElementById('mk-menu'); }

function showMarkMenu(x, y) {
  const el = markMenu();
  if (!el) return;
  el.hidden = false;
  el.style.left = x + 'px';
  el.style.top = y + 'px';
  const r = el.getBoundingClientRect();
  if (r.right > window.innerWidth - 8) el.style.left = Math.max(8, window.innerWidth - r.width - 8) + 'px';
  if (r.bottom > window.innerHeight - 8) el.style.top = Math.max(8, window.innerHeight - r.height - 8) + 'px';
}

function hideMarkMenu() {
  const el = markMenu();
  if (el) el.hidden = true;
}

document.addEventListener('contextmenu', function (e) {
  // 侧栏笔记行有自己的一套右键菜单，别走正文那套
  if (e.target && e.target.closest) {
    const row = e.target.closest('.note-item');
    if (row) {
      e.preventDefault();
      e.stopPropagation();
      openRowMenu(row, e.clientX, e.clientY);
      return;
    }
  }
  if (!view) return;
  // WebView2 自带的右键菜单已在宿主关掉，这里统一用自己的：没选文字就只留剪切/粘贴那几项
  e.preventDefault();
  e.stopPropagation();
  const el = markMenu();
  if (!el) return;
  const hasSel = !view.state.selection.main.empty;
  el.querySelectorAll('[data-markonly]').forEach(function (n) { n.hidden = !hasSel; });
  // 点在图上不弹剪切/复制：图的引用复制在图片块上本来就没有意义
  const onImg = !!(e.target && e.target.closest && e.target.closest('.cm-image-wrap'));
  el.querySelectorAll('[data-imgtoggle]').forEach(function (n) { n.hidden = onImg; });
  el.querySelectorAll('[data-imgsep]').forEach(function (n) { n.hidden = onImg; });
  showMarkMenu(e.clientX, e.clientY);
}, true);

document.addEventListener('mousedown', function (e) {
  const el = markMenu();
  if (!el || el.hidden) return;
  if (el.contains(e.target)) return;
  hideMarkMenu();
}, true);

document.addEventListener('keydown', function (e) {
  if (e.key === 'Escape') hideMarkMenu();
}, true);

document.addEventListener('click', function (e) {
  const el = markMenu();
  if (!el || el.hidden) return;
  const t = e.target;
  const sw = t.closest ? t.closest('.mk-sw') : null;
  if (sw) {
    applyMarkSelection(parseInt(sw.getAttribute('data-c'), 10) || 0);
    hideMarkMenu();
    if (view) view.focus();
    return;
  }
  const it = t.closest ? t.closest('.mk-item') : null;
  if (it) {
    runMenuAction(it.getAttribute('data-act'));
    hideMarkMenu();
    if (view) view.focus();
  }
});

// 点到正文文字（而不是图）就把「最后点的图」作废，免得空选区复制到一张老图
document.addEventListener('mousedown', function (e) {
  const tg = e.target;
  if (!tg || !tg.closest) return;
  if (tg.closest('.cm-content') && !tg.closest('.cm-image-wrap')) lastImgLine = -1;
});

function runMenuAction(act) {
  if (!view) return;
  const sel = view.state.selection.main;
  const text = view.state.sliceDoc(sel.from, sel.to);  switch (act) {
    case 'clear': clearMarkSelection(); break;
    case 'clearAll': clearAllMarks(); break;
    case 'copy':
      if (text) copyToClipboard(text);
      else {
        // 没选中任何字 = 多半是点在图上：复制这张图的引用行
        const refs = imageRefsAtCursor();
        if (refs) copyToClipboard(refs);
      }
      break;
    case 'cut':
      if (text) {
        copyToClipboard(text);
        view.dispatch(view.state.replaceSelection(''));
      }
      break;
    case 'paste': pasteFromClipboard(); break;
    case 'fold': foldSelectedLines(); break;
    case 'unfold': unfoldAtCaret(); break;
    case 'unfoldAll': unfoldAllFolds(); break;
    case 'number': numberSelectedLines('toggle'); break;
    case 'unnumber': numberSelectedLines('off'); break;
    case 'selectAll':
      view.dispatch({ selection: { anchor: 0, head: view.state.doc.length } });
      break;
  }
}

function copyToClipboard(text) {
  if (!text) return;
  try {
    if (navigator.clipboard && navigator.clipboard.writeText) {
      navigator.clipboard.writeText(text);
      return;
    }
  } catch (e) { }
  const ta = document.createElement('textarea');
  ta.value = text;
  ta.style.position = 'fixed';
  ta.style.left = '-9999px';
  document.body.appendChild(ta);
  ta.select();
  try { document.execCommand('copy'); } catch (e) { }
  document.body.removeChild(ta);
}

function pasteFromClipboard() {  // 右键菜单「粘贴」：交给宿主直接读系统剪贴板。
  // 网页里的 clipboard.read 在 WebView2 要授权，实测还会一直挂着不返回，
  // 图片更读不到，所以这条路一律走宿主。
  post({ type: 'pasteNative' });
}

/// 光标/最后点过的图所在那一行如果是图片引用行，返回整行文本（就是一串 ![[…]]）。
/// 图片在编辑器里是「藏掉源码只画图」的，光标停在图上时选区是空的，
/// 浏览器复制空内容 → 剪贴板里还是上一次的旧文字，粘出来自然不对。
function imageRefsAtCursor() {
  if (!view) return '';
  let pos = lastImgLine;
  if (pos < 0 || pos > view.state.doc.length) pos = view.state.selection.main.head;
  if (pos < 0 || pos > view.state.doc.length) return '';
  const line = view.state.doc.lineAt(pos);
  const t = line.text.trim();
  if (!t || t.indexOf('![') < 0) return '';
  return t;
}

// 空选区按 Ctrl+C：内容换成图片引用行，粘到别处（或同一篇笔记下面）就又是一张图。
document.addEventListener('copy', function (e) {
  if (!view) return;
  const sel = view.state.selection.main;
  if (!sel.empty) return;          // 有选中文字时照旧复制文字
  const refs = imageRefsAtCursor();
  if (!refs) return;
  e.preventDefault();
  if (e.clipboardData) e.clipboardData.setData('text/plain', refs);
  else copyToClipboard(refs);
});

// 空选区按 Ctrl+X：等于「复制引用 + 删掉这一行」，和对着图按剪切的直觉一致
document.addEventListener('cut', function (e) {
  if (!view) return;
  const sel = view.state.selection.main;
  if (!sel.empty) return;
  const refs = imageRefsAtCursor();
  if (!refs) return;
  e.preventDefault();
  if (e.clipboardData) e.clipboardData.setData('text/plain', refs);
  else copyToClipboard(refs);

  const pos = lastImgLine >= 0 && lastImgLine <= view.state.doc.length
    ? lastImgLine : view.state.selection.main.head;
  const line = view.state.doc.lineAt(pos);
  const to = line.to < view.state.doc.length ? line.to + 1 : line.to;
  view.dispatch({
    changes: { from: line.from, to: to, insert: '' },
    selection: { anchor: Math.min(line.from, view.state.doc.length) }
  });
  lastImgLine = -1;
  view.focus();
});

// ---------------------------------------------------------------- 文字折叠
// 旧版 MemoPad 的折叠是「手工分块」：选中几行按 F7，把这几行收起来，首行留着当标题。
// 折叠块记在 foldBlocks 里，文本一改就跟着平移；左侧折叠槽的 ▾/▸ 点一下也能收放。

const addFoldBlock = StateEffect.define();
const removeFoldBlock = StateEffect.define();
const clearFoldBlocks = StateEffect.define();

const foldBlocksField = StateField.define({
  create() { return []; },
  update(blocks, tr) {
    let next = blocks;
    if (tr.docChanged) {
      const mapped = [];
      for (const b of blocks) {
        const lineStart = tr.changes.mapPos(b.lineStart, -1);
        const to = tr.changes.mapPos(b.to, 1);
        if (to > lineStart) mapped.push({ lineStart: lineStart, to: to });
      }
      next = mapped;
    }
    for (const e of tr.effects) {
      if (e.is(addFoldBlock)) {
        const v = e.value;
        if (!next.some(function (b) { return b.lineStart === v.lineStart; })) {
          next = next.concat([{ lineStart: v.lineStart, to: v.to }]);
        }
      } else if (e.is(removeFoldBlock)) {
        next = next.filter(function (b) { return b.lineStart !== e.value.lineStart; });
      } else if (e.is(clearFoldBlocks)) {
        next = [];
      }
    }
    return next;
  }
});

/// 折叠块首行 → 可折范围。左侧槽靠它知道哪一行有折叠点。
const foldServiceExt = foldService.of(function (state, lineStart) {
  const blocks = state.field(foldBlocksField, false);
  if (!blocks) return null;
  for (const b of blocks) {
    const line = state.doc.lineAt(b.lineStart);
    if (line.from === lineStart) return { from: line.to, to: b.to };
  }
  return null;
});

/// 某个位置落在哪个已折叠区间里
function foldedAt(state, pos) {
  let hit = null;
  foldedRanges(state).between(pos, pos, function (from, to) { hit = { from: from, to: to }; });
  return hit;
}

/// F7：折起选中的多行。首行已经是折叠头时，这一下当展开。
function foldSelectedLines() {
  if (!view) return false;
  const st = view.state;
  const sel = st.selection.main;
  if (sel.empty) return false;

  const firstLine = st.doc.lineAt(sel.from);
  const lastLine = st.doc.lineAt(sel.to > sel.from ? sel.to - 1 : sel.to);
  if (lastLine.number <= firstLine.number) return false;

  // 首行已经折着 → 切换成展开
  const existing = foldedAt(st, firstLine.from);
  if (existing) {
    view.dispatch({
      effects: [
        unfoldEffect.of(existing),
        removeFoldBlock.of({ lineStart: firstLine.from, to: lastLine.to })
      ]
    });
    return true;
  }

  // 折叠从首行行尾起算：首行文字整行留着，省略号接在它后面
  const from = firstLine.to;
  const to = lastLine.to;
  if (to <= from) return false;

  view.dispatch({
    effects: [
      addFoldBlock.of({ lineStart: firstLine.from, to: to }),
      foldEffect.of({ from: from, to: to })
    ],
    selection: EditorSelection.cursor(firstLine.from)
  });
  return true;
}

/// F8：展开光标处。光标在折叠头首行，或落进折叠区里，都展开。
function unfoldAtCaret() {
  if (!view) return false;
  const st = view.state;
  const pos = st.selection.main.head;
  const blocks = st.field(foldBlocksField);
  const line = st.doc.lineAt(pos);

  for (const b of blocks) {
    const head = st.doc.lineAt(b.lineStart);
    if (head.from === line.from) {
      const range = { from: head.to, to: b.to };
      view.dispatch({
        effects: [
          unfoldEffect.of(range),
          removeFoldBlock.of({ lineStart: head.from, to: b.to })
        ]
      });
      return true;
    }
  }

  const hit = foldedAt(st, pos);
  if (hit) {
    const head = st.doc.lineAt(hit.from);
    view.dispatch({
      effects: [
        unfoldEffect.of(hit),
        removeFoldBlock.of({ lineStart: head.from, to: hit.to })
      ]
    });
    return true;
  }
  return false;
}

/// Ctrl+Alt+X：全部展开
function unfoldAllFolds() {
  if (!view) return false;
  const ranges = [];
  foldedRanges(view.state).between(0, view.state.doc.length, function (from, to) {
    ranges.push({ from: from, to: to });
  });
  if (ranges.length === 0) return false;
  view.dispatch({
    effects: ranges.map(function (r) { return unfoldEffect.of(r); }).concat([clearFoldBlocks.of(null)])
  });
  return true;
}

// 左侧折叠槽：未折叠显示“−”，已折叠显示“+”，点一下收放
const foldGutterExt = foldGutter({
  markerDOM: function (open) {
    const d = document.createElement('div');
    d.className = 'cm-foldMarker ' + (open ? 'is-open' : 'is-closed');
    d.textContent = open ? '−' : '+';
    d.title = open ? '点击折叠这一段' : '点击展开这一段';
    return d;
  }
});

const foldConfigExt = codeFolding({
  placeholderDOM: function (v, onclick) {
    const el = document.createElement('span');
    el.className = 'cm-foldPlaceholder';
    el.textContent = '⋯';
    el.title = '已折叠，点一下展开';
    el.addEventListener('click', onclick);
    return el;
  }
});

// ---------------------------------------------------------------- 按行彩虹

function rainbowExt() {
  if (!settings.rainbow) return [];

  return ViewPlugin.fromClass(class {
    constructor(v) { this.decos = this.build(v); }
    update(u) {
      if (u.docChanged || u.viewportChanged) this.decos = this.build(u.view);
    }
    build(v) {
      const doc = v.state.doc;
      const startN = doc.lineAt(v.viewport.from).number;
      const endN = doc.lineAt(v.viewport.to).number;
      const ranges = [];
      for (let n = startN; n <= endN; n++) {
        ranges.push(Decoration.line({ class: 'rb' + ((n - 1) % 7) }).range(doc.line(n).from));
      }
      return Decoration.set(ranges, true);
    }
  }, {
    decorations: function (v) { return v.decos; }
  });
}

// ---------------------------------------------------------------- 主题

function refreshTheme() {
  if (!view) return;
  view.dispatch({
    effects: [
      themeComp.reconfigure(makeTheme()),
      rainbowComp.reconfigure(rainbowExt())
    ]
  });
}

// 自定义字体：用 FontFace 直接加载字体文件。
// 用户字体目录里的字体 Chromium 常常枚举不到，靠字体名匹配会静默回退，
// 只有把文件本身加载进来才稳。URL 带版本号，换字体时不会命中旧缓存。
function ensureCustomFont() {
  const url = settings.customFontUrl || '';
  if (!url) {
    if (customFontReady) {
      customFontReady = false;
      refreshTheme();
    }
    return;
  }
  if (url === customFontUrl) return;   // 同一个文件，已经加载过或正在加载
  customFontUrl = url;
  customFontReady = false;
  customFontLoading = true;
  try {
    const face = new FontFace('MemoPadCustom', 'url(' + url + ')');
    face.load().then(function (f) {
      document.fonts.add(f);
      customFontReady = true;
      customFontLoading = false;
      refreshTheme();
    }).catch(function () {
      customFontReady = false;
      customFontLoading = false;
      refreshTheme();
    });
  } catch (e) {
    customFontLoading = false;
  }
}

function makeTheme() {
  const spec = {
    '&': {
      height: '100%',
      backgroundColor: settings.background || '#FFFFFF',
      color: settings.foreground
    },
    '.cm-gutters': {
      // 折叠槽跟着正文底色走，否则会漏出一条背景色的窄缝
      backgroundColor: settings.background || '#FFFFFF',
      border: 'none',
      color: 'rgba(0,0,0,.38)'
    },
    '.cm-scroller': {
      overflow: 'auto',
      // 自定义字体（@font-face 加载的那个）优先，加载失败就落到普通字体栈
      fontFamily: (customFontReady ? '"MemoPadCustom", ' : '') + settings.fontFamily,
      fontSize: settings.fontSize + 'px',
      lineHeight: settings.lineHeight + 'px'
    },
    '.cm-content': {
      // 正文居中限宽，两侧留白，像文档页；图片宽度跟着正文宽度走。
      // 「查看 → 正文居中限宽」关掉后回到铺满窗口。
      flexGrow: settings.contentMaxWidth === false ? '1' : '0',
      flexBasis: settings.contentMaxWidth === false ? 'auto' : '880px',
      maxWidth: '100%',
      margin: settings.contentMaxWidth === false ? '0' : '0 auto',
      padding: '24px 32px 80px',
      caretColor: settings.foreground,
      minHeight: '100%',
      // 正文纸页直接用「查看 → 背景色」选的颜色，选什么就看到什么
      backgroundColor: settings.background || '#FFFFFF'
    },
    '.cm-scroller::-webkit-scrollbar': { width: '10px', height: '10px' },
    '.cm-scroller::-webkit-scrollbar-thumb': { background: '#D6D6CF', borderRadius: '5px' },
    '.cm-scroller::-webkit-scrollbar-thumb:hover': { background: '#BEBEB6' },
    '.cm-scroller::-webkit-scrollbar-track': { background: 'transparent' },
    '.cm-line': { padding: '0' },
    '.cm-foldGutter': { width: '16px', color: 'rgba(0,0,0,.52)' },
    '.cm-foldGutter .cm-gutterElement': { padding: '0', cursor: 'pointer', textAlign: 'center' },
    '.cm-foldMarker': {
      display: 'flex', alignItems: 'center', justifyContent: 'center',
      height: '100%', fontSize: '12px', lineHeight: '1', fontWeight: '700',
      fontFamily: '"Segoe UI", "Microsoft YaHei UI", sans-serif',
      userSelect: 'none', textAlign: 'center'
    },
    '.cm-foldMarker.is-closed': { color: 'rgba(0,0,0,.62)' },
    '.cm-foldPlaceholder': {
      margin: '0 3px',
      padding: '0 5px',
      borderRadius: '3px',
      color: 'rgba(0,0,0,.45)',
      fontSize: '85%',
      cursor: 'pointer'
    },
    '&.cm-focused': { outline: 'none' },
    // 正文和条纹都给 .cm-content/.cm-line 上了底色，而 CM6 的选区层、光标层是 z-index:-1，
    // 会被不透明底色盖住（表现为拖选看不到高亮、光标消失）。把它们抬到正文之上。
    '.cm-selectionLayer, .cm-cursorLayer': { zIndex: '2 !important', pointerEvents: 'none' },
    '.cm-cursor, .cm-dropCursor': { borderLeftColor: settings.foreground },
    // 选区层现在在文字之上，底色必须半透明，否则会像色块一样把字盖住。
    // CM6 自带的是不透明 #d7d4f0，用 !important 压掉。
    '.cm-selectionLayer .cm-selectionBackground': {
      backgroundColor: 'rgba(30,136,229,.22) !important'
    }
  };
  // 斑马纹：偶数行浅底，便于分行
  if (settings.zebra) {
    spec['.cm-line:nth-child(even)'] = { backgroundColor: 'rgba(0,0,0,.045)' };
  }
  return EditorView.theme(spec, { dark: false });
}

// ---------------------------------------------------------------- 保存

function sendSave() {
  if (!view) return;
  const text = view.state.doc.toString();
  const CHUNK = 60000;
  post({ type: 'saveBegin', length: text.length });
  for (let i = 0; i < text.length; i += CHUNK) {
    post({ type: 'saveChunk', data: text.slice(i, i + CHUNK) });
  }
  post({ type: 'saveEnd' });
}

// ---------------------------------------------------------------- 状态回报

let statsTimer = 0;
function scheduleStats() {
  clearTimeout(statsTimer);
  statsTimer = setTimeout(function () {
    if (!view) return;
    const d = view.state.doc;
    post({ type: 'stats', chars: d.length, lines: d.lines });
    updateSub(d.length, d.lines);
    refreshActiveLabel();
  }, 200);
}

// ---------------------------------------------------------------- 缩放

function applyZoom(z, silent) {
  zoom = Math.max(0.2, Math.min(6, z));
  const wrap = document.getElementById('wrap');
  // 100% 时如果用 scale(1)，浏览器会把这一层当成"没缩放"的静态画面，
  // 后插入的图片不会被重新画出来（已经实测：260% 正常、100% 空白）。
  // 故意偏开一点点，让它走正常缩放路径。
  wrap.style.transform = 'scale(' + zoom + ')';
  wrap.style.width = (100 / zoom) + '%';
  wrap.style.height = (100 / zoom) + '%';
  var cz = document.getElementById('chip-zoom');
  if (cz) cz.textContent = Math.round(zoom * 100) + '%';
  if (!silent) post({ type: 'zoom', percent: Math.round(zoom * 100) });
  // 缩放会把光标位置整体挪走，候选框跟着重摆一次
  if (wikiPop && view && wikiFrom >= 0) {
    requestAnimationFrame(function () { if (wikiPop) placeWikiPop(view, wikiFrom); });
  }
}

window.addEventListener('wheel', function (e) {
  if (lb && lb.open) return;        // 大图预览时滚轮是缩放这张图，不动正文
  if (!e.ctrlKey) return;
  e.preventDefault();
  applyZoom(zoom + (e.deltaY < 0 ? 0.1 : -0.1));
}, { passive: false });

// 自己画的查找条：一行放得下「查找 / 上一个 / 下一个 / 替换 / 全部替换」
let lastFindKw = '';

function findPanel(view) {
  const dom = document.createElement('div');
  dom.className = 'fb';
  dom.innerHTML =
    '<input class="fb-in" name="search" placeholder="查找" spellcheck="false">' +
    '<span class="fb-num"></span>' +
    '<button class="fb-btn" data-a="prev" title="上一个（Shift+Enter）">↑</button>' +
    '<button class="fb-btn" data-a="next" title="下一个（Enter）">↓</button>' +
    '<span class="fb-sep"></span>' +
    '<input class="fb-in fb-rep" name="replace" placeholder="替换为" spellcheck="false">' +
    '<button class="fb-btn" data-a="rep">替换</button>' +
    '<button class="fb-btn" data-a="repall">全部替换</button>' +
    '<button class="fb-btn fb-close" data-a="close" title="关闭（Esc）">×</button>';

  const si = dom.querySelector('[name="search"]');
  const ri = dom.querySelector('[name="replace"]');
  const num = dom.querySelector('.fb-num');

  function count() {
    const kw = si.value;
    if (!kw) { num.textContent = ''; return; }
    const text = view.state.doc.toString().toLowerCase();
    const k = kw.toLowerCase();
    let from = 0, n = 0;
    while (n < 9999) {
      const i = text.indexOf(k, from);
      if (i < 0) break;
      n++;
      from = i + k.length;
    }
    num.textContent = n ? n + ' 处' : '无匹配';
    num.classList.toggle('fb-none', !n);
  }

  function apply() {
    lastFindKw = si.value;
    view.dispatch({
      effects: setSearchQuery.of(new SearchQuery({ search: si.value, replace: ri.value }))
    });
    count();
  }

  si.addEventListener('input', apply);
  ri.addEventListener('input', function () {
    view.dispatch({ effects: setSearchQuery.of(new SearchQuery({ search: si.value, replace: ri.value })) });
  });
  si.addEventListener('keydown', function (e) {
    if (e.key === 'Enter') {
      e.preventDefault();
      if (e.shiftKey) findPrevious(view); else findNext(view);
      count();
    } else if (e.key === 'Escape') {
      e.preventDefault();
      closeSearchPanel(view);
    }
  });
  ri.addEventListener('keydown', function (e) {
    if (e.key === 'Enter') { e.preventDefault(); replaceNext(view); count(); }
    else if (e.key === 'Escape') { e.preventDefault(); closeSearchPanel(view); }
  });
  // 别让点击冒到编辑器里丢了焦点
  dom.addEventListener('mousedown', function (e) { e.stopPropagation(); });
  dom.addEventListener('click', function (e) {
    const b = e.target.closest ? e.target.closest('button') : null;
    if (!b) return;
    const a = b.getAttribute('data-a');
    if (a === 'next') findNext(view);
    else if (a === 'prev') findPrevious(view);
    else if (a === 'rep') replaceNext(view);
    else if (a === 'repall') replaceAll(view);
    else if (a === 'close') { closeSearchPanel(view); return; }
    count();
  });

  return {
    dom: dom,
    top: true,
    mount: function () {
      si.value = lastFindKw;
      si.focus();
      si.select();
      if (lastFindKw) { count(); }
    },
    update: function (u) { if (u.docChanged) count(); }
  };
}

// ---------------------------------------------------------------- [[笔记]] 链接
// 语法跟 Obsidian 一样：[[标题]] 或 [[标题|显示名]]。方括号藏起来，只留蓝色文字，点一下跳过去。
const LINK_RE = /(?<!!)\[\[([^\[\]|\n]+?)(?:\|([^\[\]\n]*))?\]\]/g;

function buildLinkDecos(view) {
  const out = [];
  for (const vr of view.visibleRanges) {
    const text = view.state.sliceDoc(vr.from, vr.to);
    LINK_RE.lastIndex = 0;
    let m;
    while ((m = LINK_RE.exec(text)) !== null) {
      const start = vr.from + m.index;
      const whole = m[0];
      const end = start + whole.length;
      const name = (m[1] || '').trim();
      if (!name) continue;
      const nameStart = start + 2;
      let visStart = nameStart;
      const visEnd = end - 2;
      if (m[2] !== undefined) {
        const bar = whole.indexOf('|');
        visStart = start + bar + 1;
      }
      out.push(Decoration.replace({}).range(start, nameStart));
      if (visStart > nameStart) out.push(Decoration.replace({}).range(nameStart, visStart));
      out.push(Decoration.mark({ class: 'cm-note-link', attributes: { 'data-note': name } }).range(visStart, visEnd));
      out.push(Decoration.replace({}).range(visEnd, end));
    }
  }
  return Decoration.set(out, true);
}

const linkPlugin = ViewPlugin.fromClass(class {
  constructor(view) { this.decos = buildLinkDecos(view); }
  update(u) {
    if (u.docChanged || u.viewportChanged) this.decos = buildLinkDecos(u.view);
  }
}, {
  decorations: function (v) { return v.decos; }
});

// 笔记标题清单（[[ 自动补全用），同名只留一个
function noteTitles() {
  const seen = Object.create(null);
  const out = [];
  chromeNotes.concat(chromeArch).forEach(function (n) {
    let t = previewOfText(n.v || '').trim();
    if (!t) t = String(n.n || '').replace(/\.[^.]+$/, '');
    if (!t) return;
    const k = t.toLowerCase();
    if (seen[k]) return;
    seen[k] = 1;
    out.push({ title: t, path: n.p });
  });
  return out;
}

// 按标题打开：先在已知清单里找，找不到交给宿主全盘扫（还没有就新建一篇）
function openWiki(name) {
  const key = String(name || '').trim();
  if (!key) return;
  const lower = key.toLowerCase();
  const all = chromeNotes.concat(chromeArch);
  for (let i = 0; i < all.length; i++) {
    const n = all[i];
    const t = previewOfText(n.v || '').trim().toLowerCase();
    const base = String(n.n || '').replace(/\.[^.]+$/, '').toLowerCase();
    if (t === lower || base === lower) {
      armJump('', '');
      post({ type: 'openNote', path: n.p });
      return;
    }
  }
  armJump('', '');
  post({ type: 'openNoteByName', name: key });
}

// ---- 反向链接：哪些笔记里写了 [[当前这篇]]
let blSeq = 0;
let blTimer = 0;

function currentTitle() {
  if (!view) return '';
  return previewOfText(view.state.doc.toString()).trim();
}

function requestBacklinks() {
  if (!view) { renderBacklinks('', []); return; }
  var p = activeNotePath();
  var name = currentTitle();
  if (!p || !name) { renderBacklinks(p, []); return; }
  if (blTimer) clearTimeout(blTimer);
  blTimer = setTimeout(function () {
    blSeq++;
    post({ type: 'backlinks', name: name, path: p, seq: blSeq });
  }, 220);
}

function bkLabel(it) {
  var raw = String(it && it.title || '').split(/[\r\n]+/);
  var line = '';
  for (var i = 0; i < raw.length; i++) {
    if (raw[i].trim()) { line = raw[i].trim(); break; }
  }
  if (!line) line = String((it && it.p) || '').split(/[\\/]/).pop();
  if (line.length > 22) line = line.slice(0, 22) + '…';
  return line;
}

/// 选中范围碰到图片行时，给那一整块加蓝框；选到别处就去掉。
/// 图片的源码行被 Decoration.replace 藏起来了，选中它时正文里看不出任何痕迹，
/// 不给个框用户会以为"点了没反应"。
function syncImageSelection(v) {
  if (!v || !v.dom) return;
  var wraps = v.dom.querySelectorAll('.cm-image-wrap');
  if (!wraps.length) return;
  var sel = v.state.selection.main;
  var hasSel = sel.from !== sel.to;
  for (var i = 0; i < wraps.length; i++) {
    var w = wraps[i];
    // 网格块记的是整段范围，单图块只记行首
    var rf = parseInt(w.dataset.from, 10);
    var rt = parseInt(w.dataset.to, 10);
    if (isFinite(rf) && isFinite(rt)) {
      w.classList.toggle('is-selected', hasSel && sel.from <= rt && sel.to >= rf);
      continue;
    }
    var lf = parseInt(w.dataset.lineFrom, 10);
    if (!isFinite(lf) || lf < 0 || lf > v.state.doc.length) {
      w.classList.remove('is-selected');
      continue;
    }
    var line = v.state.doc.lineAt(lf);
    var hit = hasSel && sel.from <= line.to && sel.to >= line.from;
    w.classList.toggle('is-selected', hit);
  }
}

function renderBacklinks(path, items) {
  var bar = document.getElementById('backlinks');
  var list = document.getElementById('bk-list');
  var cnt = document.getElementById('bk-count');
  if (!bar || !list) return;
  if (!path || !items || !items.length) {
    bar.hidden = true;
    list.innerHTML = '';
    if (cnt) cnt.textContent = '0';
    return;
  }
  bar.hidden = false;
  if (cnt) cnt.textContent = String(items.length);
  list.innerHTML = '';
  items.forEach(function (it) {
    var c = document.createElement('span');
    c.className = 'bk-chip';
    c.textContent = bkLabel(it);
    if (it.c > 1) {
      var i = document.createElement('i');
      i.textContent = it.c + ' 处';
      c.appendChild(i);
    }
    c.title = it.p;
    c.addEventListener('click', function () {
      armJump(currentTitle(), it.p);
      post({ type: 'openNote', path: it.p });
    });
    list.appendChild(c);
  });
}

// ---- [[ 自动补全
let wikiPop = null;
let wikiItems = [];
let wikiSel = 0;
let wikiFrom = -1;      // [[ 的位置
let wikiQuery = '';
let wikiTimer = 0;

function closeWikiPop() {
  if (wikiPop && wikiPop.parentNode) wikiPop.parentNode.removeChild(wikiPop);
  wikiPop = null;
  wikiItems = [];
  wikiFrom = -1;
}

function renderWikiPop(view, query, at) {
  wikiQuery = query;
  const q = query.toLowerCase();
  const all = noteTitles();
  const list = [];
  for (let i = 0; i < all.length && list.length < 8; i++) {
    if (!q || all[i].title.toLowerCase().indexOf(q) >= 0) list.push(all[i]);
  }
  if (!list.length && query.trim()) list.push({ title: query.trim(), path: '', fresh: true });
  if (!list.length) { closeWikiPop(); return; }

  wikiItems = list;
  if (wikiSel >= wikiItems.length) wikiSel = 0;

  if (!wikiPop) {
    wikiPop = document.createElement('div');
    wikiPop.className = 'wiki-pop';
    document.body.appendChild(wikiPop);
  }
  wikiPop.innerHTML = '';
  list.forEach(function (it, i) {
    const d = document.createElement('div');
    d.className = 'wiki-item' + (i === wikiSel ? ' on' : '');
    d.textContent = it.title + (it.fresh ? '（新建）' : '');
    d.addEventListener('mousedown', function (ev) {
      ev.preventDefault();
      wikiSel = i;
      wikiInsert(view);
    });
    wikiPop.appendChild(d);
  });

  if (!wikiReBound) bindWikiReposition(view);
  placeWikiPop(view, at);
}

// 弹层跟着光标走：优先量真实光标 DOM，缩放/DPI 下比 CM 自己算的坐标靠谱
let wikiReBound = false;

function bindWikiReposition(view) {
  wikiReBound = true;
  const again = function () {
    // 尺寸刚变时布局还没重排，量到的光标坐标是旧的，等一帧再摆
    if (!wikiPop || wikiFrom < 0) return;
    requestAnimationFrame(function () {
      setTimeout(function () {
        if (wikiPop && wikiFrom >= 0) placeWikiPop(view, wikiFrom);
      }, 30);
    });
  };
  window.addEventListener('resize', again);
  if (view.scrollDOM) view.scrollDOM.addEventListener('scroll', again, { passive: true });
}

function wikiAnchorRect(view, at) {
  const c = view.dom.querySelector('.cm-cursor');
  if (c) {
    const cr = c.getBoundingClientRect();
    if (cr && cr.height > 0) return cr;
  }
  return view.coordsAtPos(at);
}

function placeWikiPop(view, at) {
  if (!wikiPop) return;
  const r = wikiAnchorRect(view, at);
  if (!r) return;
  const vLeft = r.left;
  let vTop = r.bottom + 4;
  const put = function (l, t) {
    wikiPop.style.left = Math.round(l) + 'px';
    wikiPop.style.top = Math.round(t) + 'px';
  };
  put(vLeft, vTop);
  let rect = wikiPop.getBoundingClientRect();
  const overX = rect.right - (innerWidth - 8);
  if (overX > 0) {
    put(vLeft - overX, vTop);
    rect = wikiPop.getBoundingClientRect();
  }
  if (rect.bottom > innerHeight - 8) {
    vTop = r.top - rect.height - 6;
    put(vLeft, vTop);
  }
}

function wikiInsert(view) {
  if (!wikiPop || !wikiItems.length) return false;
  const it = wikiItems[wikiSel];
  const head = view.state.selection.main.head;
  const from = (wikiFrom >= 0 && wikiFrom <= head) ? wikiFrom : head;
  const ins = it.title + ']]';
  closeWikiPop();
  view.dispatch({
    changes: { from: from, to: head, insert: ins },
    selection: { anchor: from + ins.length }
  });
  return true;
}

/// 光标前面是不是「[[关键字」，是就把候选弹出来
function wikiCheck(view) {
  const sel = view.state.selection.main;
  if (!sel.empty) { closeWikiPop(); return; }
  const pos = sel.head;
  const from = Math.max(0, pos - 80);
  const before = view.state.sliceDoc(from, pos);
  const m = /\[\[([^\[\]\n|]*)$/.exec(before);
  if (!m || m[1].length > 40) { closeWikiPop(); return; }
  wikiFrom = pos - m[1].length;
  renderWikiPop(view, m[1], wikiFrom);
}

function wikiKey(act) {
  if (!wikiPop) return false;
  if (act === 'down') {
    wikiSel = (wikiSel + 1) % wikiItems.length;
    renderWikiPop(view, wikiQuery, wikiFrom);
    return true;
  }
  if (act === 'up') {
    wikiSel = (wikiSel + wikiItems.length - 1) % wikiItems.length;
    renderWikiPop(view, wikiQuery, wikiFrom);
    return true;
  }
  if (act === 'enter') return wikiInsert(view);
  if (act === 'esc') { closeWikiPop(); return true; }
  return false;
}

// ---------------------------------------------------------------- 编辑器创建

// 「从侧栏搜索点进来」时，把命中的词在正文里标黄并滚过去
let hitKw = '';
const hitEffect = StateEffect.define();

function buildHitDecos(state) {
  if (!hitKw) return Decoration.none;
  const text = state.doc.toString().toLowerCase();
  const k = hitKw.toLowerCase();
  if (!k) return Decoration.none;
  const marks = [];
  let from = 0, n = 0;
  while (n < 400) {
    const idx = text.indexOf(k, from);
    if (idx < 0) break;
    marks.push(Decoration.mark({ class: 'cm-kw-hit' }).range(idx, idx + k.length));
    from = idx + k.length;
    n++;
  }
  return marks.length ? Decoration.set(marks, true) : Decoration.none;
}

const searchHitField = StateField.define({
  create: function () { return Decoration.none; },
  update: function (deco, tr) {
    let need = tr.docChanged;
    for (let i = 0; i < tr.effects.length; i++) {
      const e = tr.effects[i];
      if (e.is(hitEffect)) { hitKw = e.value || ''; need = true; }
    }
    return need ? buildHitDecos(tr.state) : deco;
  },
  provide: function (f) { return EditorView.decorations.from(f); }
});

function clearHitHl() {
  if (!view) return;
  if (!hitKw) return;
  hitKw = '';
  view.dispatch({ effects: hitEffect.of('') });
}

/// 在正文里找第一处命中：选中它、滚到屏幕中间、其它命中标黄
function jumpToKw(kw) {
  if (!view || !kw) return false;
  const text = view.state.doc.toString();
  const idx = text.toLowerCase().indexOf(kw.toLowerCase());
  if (idx < 0) { hitKw = ''; view.dispatch({ effects: hitEffect.of('') }); return false; }
  view.dispatch({
    effects: [hitEffect.of(kw), EditorView.scrollIntoView(idx, { y: 'center' })],
    selection: { anchor: idx, head: idx + kw.length }
  });
  view.focus();
  return true;
}

function buildExtensions(initialMarks) {
  return [
    drawSelection(),
    EditorView.lineWrapping,
    history(),
    // Ctrl+F 查找/替换（面板贴在编辑区顶部，样式见 editor.html 的 .cm-panel.cm-search）
    EditorState.phrases.of(SEARCH_PHRASES),
    search({ top: true, createPanel: findPanel }),
    searchHitField,
    keymap.of([
      { key: 'Mod-s', run: function () { sendSave(); return true; } },
      { key: 'Escape', run: function () {
        if (wikiPop) { closeWikiPop(); return true; }
        clearHitHl();
        return false;
      } },
      // [[ 补全：只在候选框开着时接管方向键/回车
      { key: 'ArrowDown', run: function () { return wikiKey('down'); } },
      { key: 'ArrowUp', run: function () { return wikiKey('up'); } },
      { key: 'Enter', run: function () { return wikiKey('enter'); } },
      // 呼出笔记列表。WebView2 会吞掉窗体菜单的快捷键，所以在这里接一手
      { key: 'Mod-l', run: function () { post({ type: 'showNoteList' }); return true; } },
      // Ctrl+V：和右键菜单「粘贴」一样交给宿主读系统剪贴板（图片 / 复制过来的文件 / 文字），
      // 否则网页 paste 事件只认图片，从资源管理器复制的视频文件会被直接忽略
      { key: 'Mod-v', run: function () { pasteFromClipboard(); return true; } },
      { key: 'Mod-s', run: function () { sendSave(); return true; } },
      { key: 'Mod-n', run: function () { post({ type: 'newNote' }); return true; } },
      { key: 'Mod-o', run: function () { post({ type: 'openDialog' }); return true; } },
      // Ctrl+D：在光标处插入「日期 星期 天气」，写当天记录用
      { key: 'Mod-d', run: function () { post({ type: 'insertDate' }); return true; } },
      // Ctrl+Shift+N：选中行加 1. 2. 3. 序号，已有编号则取消
      { key: 'Mod-Shift-n', run: function () { numberSelectedLines('toggle'); return true; } },
      // 折叠：选中几行 F7、光标处 F8、全展开 Ctrl+Alt+X（与旧版一致）
      { key: 'F7', run: function () { return foldSelectedLines(); } },
      { key: 'F8', run: function () { return unfoldAtCaret(); } },
      { key: 'Ctrl-Alt-x', run: function () { return unfoldAllFolds(); } },
      indentWithTab
    ].concat(defaultKeymap, historyKeymap, searchKeymap)),
    themeComp.of(makeTheme()),
    rainbowComp.of(rainbowExt()),
    imageField,
    tickField,
    tickHoverExt,
    foldBlocksField,
    foldServiceExt,
    foldConfigExt,
    foldGutterExt,
    linkPlugin,
    markField.init(function (state) { return buildMarkDecos(initialMarks || [], state.doc.length); }),
    EditorView.updateListener.of(function (u) {
      if (u.docChanged || u.selectionSet) {
        // 图片块的源码被藏起来了，选中它时正文上看不出任何反应，
        // 所以给整块加一圈蓝框，让"选中了"这件事可见。
        if (u.view) requestAnimationFrame(function () { syncImageSelection(u.view); });
      }
      // 切标签也会触发一次 update，不能算作改动
      if (u.docChanged || u.selectionSet) {
        if (wikiTimer) clearTimeout(wikiTimer);
        wikiTimer = setTimeout(function () { if (view) wikiCheck(view); }, 40);
      }
      if (switching) return;
      if (u.docChanged) {
        scheduleStats();
        // 行号会随改动平移，旧的「最后点的图」行号不再可信
        lastImgLine = -1;
        // 每次改动都把最新 state 存回这个标签的槽位：切走再切回、以及标签栏预览
        // 都读它，慢一步就会拿到旧文本。
        states.set(activeId, u.state);
        // 只在干净→脏的那一刻上报，否则每敲一个字都要重建一次标签栏
        if (!dirty) {
          dirty = true;
          setSavedFlag(false);
          post({ type: 'dirty', id: activeId, dirty: true });
        }
        bumpTouch();
      }
    })
  ];
}

/// 新建一个标签的编辑状态。第一次调用时顺带把 EditorView 挂上。
function openTabState(id, text, marks, cursor) {
  const st = EditorState.create({
    doc: text,
    selection: { anchor: Math.max(0, Math.min(cursor || 0, text.length)) },
    extensions: buildExtensions(marks)
  });
  states.set(id, st);
  if (!view) {
    view = new EditorView({ state: st, parent: document.getElementById('editor') });
    // [[笔记]] 链接：按住左键点一下直接跳过去
    view.dom.addEventListener('mousedown', function (e) {
      const t = e.target && e.target.closest ? e.target.closest('.cm-note-link') : null;
      if (!t || e.button !== 0) return;
      e.preventDefault();
      e.stopPropagation();
      openWiki(t.getAttribute('data-note'));
    });
    // 点别处就收起 [[ 候选框
    view.dom.addEventListener('blur', function () { closeWikiPop(); });
    activeId = id;
    dirty = false;
    scheduleStats();
  }
}

/// 切到某个标签。state 已经在内存里，这一步不读盘、不重建，只换引用。
function activateTabState(id) {
  const st = states.get(id);
  if (!st) return;
  if (!view) {
    openTabState(id, '', []);
  }

  // 先把当前标签「顶部那一行」记下来，切回来时滚回那里
  if (view && activeId && activeId !== id) {
    // 关键：EditorState 是不可变的，view.state 才是「敲过字之后」的最新状态。
    // 不把它写回 states，切回来时 setState 拿到的是进来时的旧文本——
    // 表现就是「刚记的笔记切走再切回全没了」。
    states.set(activeId, view.state);
    const vr = view.visibleRanges;
    scrolls.set(activeId, vr.length ? vr[0].from : 0);
  }

  activeId = id;
  dirty = false;
  switching = true;
  view.setState(states.get(id));
  switching = false;

  view.focus();
  scheduleStats();
  restoreScroll(id);
  refreshActiveLabel();
  requestBacklinks();

  // 这篇已经在标签里开着、不再走 tabEnd 的情况，也要跳过去
  if (pendingJump) requestAnimationFrame(flushJump);
}

/// setState 会重建内容并重新量布局，滚回原位要等这一帧量完
function restoreScroll(id) {
  const pos = scrolls.get(id) || 0;
  if (!pos) return;
  requestAnimationFrame(function () {
    if (!view) return;
    view.dispatch({ effects: EditorView.scrollIntoView(pos, { y: 'start' }) });
  });
}

function applySettings(s) {
  if (!s) return;
  settings = Object.assign({}, settings, s);
  document.body.style.background = settings.background || '';
  const sideEl = document.getElementById('side');
  if (sideEl) sideEl.style.background = settings.background || '';
  ensureCustomFont();
  refreshTheme();
}

// ---------------------------------------------------------------- 宿主 API

// ---------------------------------------------------------------- 标签加载

/// 老版本写在行尾的 √ / ✓ 统一换成 ✅（✅ 是绿圆白勾，看着不像根号）
function normalizeTickMarks(text) {
  return text.replace(/(√|✓)([ \t]*)(?=\r?\n|$)/g, TICK + '$2');
}

/// 引用被换行截断（![[图片-\n20261202.png]]）时接回一行，否则图片永远渲染不出来
function healBrokenRefs(text) {
  return text.replace(/(!\[\[[^\[\]\r\n|]*)\r?\n([^\[\]\r\n]*\]\])/g, '$1$2');
}

function beginTabLoad(m) {
  tabLoads.set(m.id, { meta: m, parts: [] });
  if (m.title || m.file) setChromeTitle(m.title || m.file, m.dirty);
}

function endTabLoad(id) {
  const load = tabLoads.get(id);
  if (!load) return;
  tabLoads.delete(id);

  const meta = load.meta;
  const raw = load.parts.join('');
  let text = healBrokenRefs(raw);
  if (text !== raw) post({ type: 'jsLog', msg: '修复被换行截断的图片引用' });
  const norm = normalizeTickMarks(text);
  if (norm !== text) {
    text = norm;
    post({ type: 'jsLog', msg: '行尾 √ 统一成 ✅' });
  }
  const healed = text;

  window.__baseUrl = meta.baseUrl || '';
  if (meta.settings) settings = Object.assign({}, settings, meta.settings);

  // 先把图要过来，再建编辑器：读盘和建树并行，图出现得更早
  requestPrefetch(text);

  const first = !view;
  post({ type: 'jsLog', msg: 'endTabLoad marks=' + JSON.stringify(meta.marks || []) });
  openTabState(id, text, meta.marks || [], meta.cursor || 0);

  if (first) applyZoom((meta.zoom || 100) / 100, true);

  // 修过引用就把这个标签标脏，让下一次保存把接好的引用写回磁盘
  if (healed !== load.parts.join('')) {
    if (id === activeId) {
      dirty = true;
      setSavedFlag(false);
      post({ type: 'dirty', id: id, dirty: true });
    }
  }

  // 字体文件是异步加载的，先用回退字体把内容显示出来，加载完再换
  ensureCustomFont();
  refreshActiveLabel();

  flushJump();
  requestBacklinks();
  post({ type: 'ready' });
}

// 从侧栏搜索点开笔记：等这一篇真正载入后，再跳到正文第一处命中
var pendingJump = null;
var jumpWatch = 0;

function armJump(kw, path) {
  if (!kw) { pendingJump = null; clearHitHl(); return; }
  pendingJump = { kw: kw, path: path || '', at: Date.now() };
  if (jumpWatch) clearTimeout(jumpWatch);
  // 兜底：万一文件打不开、没有 tabEnd，2.5 秒后自己放弃
  jumpWatch = setTimeout(function () { pendingJump = null; jumpWatch = 0; }, 2500);
}

function activePathNow() {
  for (var i = 0; i < chromeTabs.length; i++) {
    if (chromeTabs[i].id === activeId) return chromeTabs[i].p || '';
  }
  return '';
}

function flushJump() {
  if (!pendingJump) return;
  // 还没切到目标笔记（切标签是两步：先 activate，再刷新 tabsList），先别跳，免得跳到上一页去
  var cur = activePathNow();
  if (pendingJump.path && cur && cur !== pendingJump.path) return;
  if (!view) return;
  // 正文还是上一篇的，等 tabEnd 换好了再来
  if (view.state.doc.toString().toLowerCase().indexOf(pendingJump.kw.toLowerCase()) < 0) return;
  var kw = pendingJump.kw;
  pendingJump = null;
  if (jumpWatch) { clearTimeout(jumpWatch); jumpWatch = 0; }
  requestAnimationFrame(function () { jumpToKw(kw); });
}

// 打开文档后先把图取回来存好，滚到图片位置时就不用现场等
function requestPrefetch(text) {
  const re = new RegExp(IMG_RE.source, 'g');
  const paths = [];
  const seen = new Set();
  let m;
  while ((m = re.exec(text)) !== null) {
    const raw = (m[1] || m[3] || '').trim();
    if (!raw) continue;
    if (/^(https?:|data:|blob:)/i.test(raw)) continue;   // 外链不预取
    if (isVideoRef(raw)) continue;                         // 视频走 URL 流式播放，不进图片预取
    const rel = raw.replace(/^\.?\//, '');
    if (seen.has(rel)) continue;
    seen.add(rel);
    if (requestedImgs.has(rel)) continue;
    requestedImgs.add(rel);
    paths.push(rel);
    if (paths.length >= 40) break;
  }
  if (paths.length > 0) post({ type: 'prefetchImages', paths: paths });
}

window.memo = {
  load: function (payload) {
    const id = payload.id || activeId || 1;
    beginTabLoad({ id: id, baseUrl: payload.baseUrl, settings: payload.settings, zoom: payload.zoom, marks: payload.marks });
    if (payload.text) tabLoads.get(id).parts.push(payload.text);
    endTabLoad(id);
  },
  applySettings: applySettings,
  setSaved: function () {
    dirty = false;
  },
  getText: function () { return view ? view.state.doc.toString() : ''; },
  // 给宿主调用：取任意标签的最新正文（关窗/关标签时静默存盘用）
  tabText: function (id) {
    if (id === activeId && view) return view.state.doc.toString();
    const st = states.get(id);
    return st ? st.doc.toString() : null;
  },
  // 给宿主调用：所有已建状态的标签正文，{ id: text }
  allTexts: function () {
    const out = {};
    states.forEach(function (st, id) { out[id] = st.doc.toString(); });
    return out;
  },
  // 给宿主调用：在光标处插入一行（日期天气）
  insertLineAtCursor: function (text, blank) { return insertLineAtCursor(text, blank); },
  // 给宿主调用：给选中行加/去序号
  numberLines: function (mode) { return numberSelectedLines(mode || 'toggle'); },
  focus: function () { if (view) view.focus(); },
  zoomTo: function (percent) { applyZoom(percent / 100, false); },
  // 诊断用：输出当前图片装饰的结构
  _dump: function () {
    if (!view) return 'no view';
    const f = view.state.field(imageField);
    const info = { sel: [view.state.selection.main.from, view.state.selection.main.to], lines: view.state.doc.lines, rows: [], decos: [] };
    for (const r of f.rows) info.rows.push([r.from, r.to]);
    f.decos.between(0, view.state.doc.length, function (from, to, val) {
      info.decos.push([from, to, val && val.spec && val.spec.widget ? 'widget' : String(val && val.spec && val.spec.class || '?')]);
    });
    const dom = document.querySelectorAll('.cm-image-wrap');
    info.dom = [];
    for (let i = 0; i < dom.length; i++) {
      const img = dom[i].querySelector('img');
      const rect = dom[i].getBoundingClientRect();
      info.dom.push({
        h: Math.round(rect.height),
        top: Math.round(rect.top),
        left: Math.round(rect.left),
        parent: dom[i].parentElement ? String(dom[i].parentElement.className || dom[i].parentElement.tagName) : 'none',
        grand: dom[i].parentElement && dom[i].parentElement.parentElement
          ? String(dom[i].parentElement.parentElement.className || dom[i].parentElement.parentElement.tagName) : '',
        src: img ? String(img.getAttribute('src') || '').slice(0, 12) : 'no-img',
        w: img ? img.naturalWidth : 0,
        iw: img ? Math.round(img.getBoundingClientRect().width) : 0,
        ih: img ? Math.round(img.getBoundingClientRect().height) : 0,
        vis: img ? getComputedStyle(img).visibility : '',
        op: img ? getComputedStyle(img).opacity : '',
        dp: img ? getComputedStyle(img).display : '',
        cp: img ? String(img.complete) : '',
        wrapDp: getComputedStyle(dom[i]).display,
        wrapVis: getComputedStyle(dom[i]).visibility,
        hit: String(document.elementFromPoint(rect.left + 20, rect.top + 20)?.tagName || ''),
        hitCls: String(document.elementFromPoint(rect.left + 20, rect.top + 20)?.className || '')
      });
      if (i === 0) {
        var anc = [];
        var el = dom[i];
        for (var k = 0; k < 8 && el; k++) {
          var cs = getComputedStyle(el);
          anc.push(k + ':' + (el.className || el.tagName) +
            '|cv=' + cs.contentVisibility + '|ct=' + cs.contain + '|cp=' + cs.clipPath +
            '|mk=' + cs.mask + '|ov=' + cs.overflow + '|op=' + cs.opacity +
            '|vis=' + cs.visibility + '|fl=' + cs.filter + '|tr=' + cs.transform +
            '|wc=' + cs.willChange + '|dp=' + cs.display + '|pos=' + cs.position);
          el = el.parentElement;
        }
        info.anc = anc;
      }
    }
    return JSON.stringify(info);
  },
  gotoLine: function (n) {
    if (!view) return;
    const total = view.state.doc.lines;
    const line = view.state.doc.line(Math.max(1, Math.min(total, n || 1)));
    view.dispatch({ selection: { anchor: line.from }, scrollIntoView: true });
    view.focus();
  },
  save: sendSave,
  // 仅供自动化验证：读回当前所有标记
  _marks: function () { return JSON.stringify(readMarks()); },
  _select: function (from, to) { if (view) view.dispatch({ selection: { anchor: from, head: to } }); },
  _mark: function (c) { applyMarkSelection(c); },
  _clearMark: function () { clearMarkSelection(); },
  _clearAllMarks: function () { clearAllMarks(); },
  _fold: function () { return foldSelectedLines(); },
  _unfold: function () { return unfoldAtCaret(); },
  _unfoldAll: function () { return unfoldAllFolds(); },
  _foldCount: function () {
    let n = 0;
    if (view) foldedRanges(view.state).between(0, view.state.doc.length, function () { n++; });
    return n;
  },
  // 仅供自动化验证：按序号打开第 n 张图的大图预览
  preview: function (n) {
    const imgs = document.querySelectorAll('.cm-image-wrap img');
    const im = imgs[n || 0];
    if (im && im.src) { openPreview(im.src); return true; }
    return false;
  },
  closePreview: closePreview,
  // 仅供自动化验证：在文档最前面插入一段文字
  insertAtStart: function (t) {
    if (!view) return;
    view.dispatch({ changes: { from: 0, insert: t } });
  },
  // 在光标处插入图片引用；若光标所在行不是空行，前后补换行保证独占一行。
  // 插完把光标放到引用**下一行**：留在 ]] 后面继续打字，一不留神就会把路径改坏，图当场变回源码。
  insertImageRef: function (relPath) {
    if (!view) return;
    const sel = view.state.selection.main;
    const line = view.state.doc.lineAt(sel.head);
    const isEmptyLine = line.text.trim() === '';
    const atLineStart = sel.head === line.from;
    const ref = '![[' + relPath + ']]';
    const snippet = (isEmptyLine || atLineStart) ? ref + '\n' : '\n' + ref + '\n';
    view.dispatch({
      changes: { from: sel.from, to: sel.to, insert: snippet },
      selection: { anchor: sel.from + snippet.length },
      scrollIntoView: true
    });
    view.focus();
    pasteSay('inserted');
  }
};

// 粘贴剪贴板里的图片：交给宿主落盘到附件目录，再回插引用
// 大图先缩放，避免 dataURL 过大超出 WebMessage 消息上限
function shrinkIfHuge(dataUrl, mime, cb) {
  // 1MB 以下原样发，不重编码——截图里的表格/文字一压 JPEG 就糊
  if (dataUrl.length <= 1400000) { cb(dataUrl, mime); return; }
  const img = new Image();
  img.onload = function () {
    const maxW = 1800;
    let w = img.naturalWidth || maxW;
    let h = img.naturalHeight || maxW;
    if (w > maxW) { h = Math.round(h * maxW / w); w = maxW; }
    const cv = document.createElement('canvas');
    cv.width = w;
    cv.height = h;
    cv.getContext('2d').drawImage(img, 0, 0, w, h);
    // 优先 PNG：只缩尺寸不降画质；实在太大才退回高质量 JPEG
    const png = cv.toDataURL('image/png');
    if (png.length <= 2200000) cb(png, 'image/png');
    else cb(cv.toDataURL('image/jpeg', 0.92), 'image/jpeg');
  };
  img.onerror = function () { cb(dataUrl, mime); };
  img.src = dataUrl;
}

let _pasteT0 = 0;
function pasteSay(m) {
  if (!_pasteT0) return;
  post({ type: 'jsLog', msg: 'PASTE ' + m + ' ' + Math.round(performance.now() - _pasteT0) + 'ms' });
}

// 粘贴图片时先给个立即的反馈：大图编码/落盘要几百毫秒，
// 没提示的话用户会以为"按了没反应"，然后连按好几下粘出一堆图。
let _pasteTipEl = null;
let _pasteTipTimer = 0;
function showPasteTip(text) {
  if (!_pasteTipEl) {
    _pasteTipEl = document.createElement('div');
    _pasteTipEl.id = 'paste-tip';
    document.body.appendChild(_pasteTipEl);
  }
  _pasteTipEl.textContent = text || '正在保存图片…';
  _pasteTipEl.hidden = false;
  if (_pasteTipTimer) clearTimeout(_pasteTipTimer);
  _pasteTipTimer = setTimeout(hidePasteTip, 15000);
}
function hidePasteTip() {
  if (_pasteTipTimer) { clearTimeout(_pasteTipTimer); _pasteTipTimer = 0; }
  if (_pasteTipEl) _pasteTipEl.hidden = true;
}

document.addEventListener('paste', function (e) {
  const items = e.clipboardData && e.clipboardData.items;
  if (!items) return;
  for (let i = 0; i < items.length; i++) {
    const it = items[i];
    if (it.kind !== 'file') continue;
    if (it.type && it.type.indexOf('image/') === 0) {
      e.preventDefault();
      const blob = it.getAsFile();
      _pasteT0 = performance.now();
      showPasteTip();
      pasteSay('start size=' + blob.size);
      const reader = new FileReader();
      reader.onload = function () {
        pasteSay('read');
        shrinkIfHuge(String(reader.result), it.type, function (dataUrl, mime) {
          pasteSay('shrink len=' + dataUrl.length);
          if (pasteQueue.length > 8) pasteQueue.shift();
          pasteQueue.push({ dataUrl: dataUrl, mime: mime });
          post({ type: 'pasteImage', dataUrl: dataUrl, mime: mime });
          pasteSay('posted');
        });
      };
      reader.readAsDataURL(blob);
      return;
    }
    // 非图片文件（视频等）：网页读不到真实路径，交给宿主直接读剪贴板文件列表
    e.preventDefault();
    post({ type: 'pasteNative' });
    return;
  }
});

// 原生菜单是独立的 WinForms 浮窗，网页里的点击它收不到，会一直挂在那儿。
// 除了「更多」「侧栏设置」两个开菜单的按钮，其余按下动作都通知宿主把菜单收起来。
document.addEventListener('mousedown', function (e) {
  const t = e.target;
  if (t && t.closest && t.closest('#btn-more, #btn-side-set')) return;
  post({ type: 'pageClick' });
}, true);

document.addEventListener('keydown', function (e) {
  if (e.key === 'Escape') post({ type: 'pageClick' });
}, true);

// 宿主 → 页面的消息（分块加载、保存完成、设置变更）
if (window.chrome && window.chrome.webview) {
  window.chrome.webview.addEventListener('message', function (e) {
    const m = e.data;
    if (!m || !m.type) return;

    switch (m.type) {
      case 'tabBegin':
        beginTabLoad(m);
        break;
      case 'tabChunk': {
        const tl = tabLoads.get(m.id);
        if (tl) tl.parts.push(m.data || '');
        break;
      }
      case 'tabEnd':
        endTabLoad(m.id);
        break;
      case 'activateTab':
        activateTabState(m.id);
        break;
      case 'closeTab':
        states.delete(m.id);
        scrolls.delete(m.id);
        if (activeId === m.id) activeId = 0;
        break;
      case 'saved':
        dirty = false;
        setSavedFlag(true);
        refreshActiveLabel();
        requestBacklinks();
        break;
      case 'backlinksResult':
        if (m.path && m.path === activeNotePath()) renderBacklinks(m.path, m.items || []);
        break;
      case 'settings':
        applySettings(m.settings);
        break;
      case 'insertLine':
        insertLineAtCursor(m.text || '', m.blank);
        break;
      case 'insertText':
        if (view && typeof m.text === 'string') {
          view.dispatch(view.state.replaceSelection(m.text));
          view.focus();
        }
        break;
      case 'insertImageRef':
        pasteSay('insertImageRef ' + m.path);
        hidePasteTip();
        if (m.fromPaste) {
          var pp = pasteQueue.shift();
          if (pp) imgCache.set(m.path, pp.dataUrl);
        }
        window.memo.insertImageRef(m.path);
        break;
      case 'imageData':
        imgCache.set(m.path, m.dataUrl);
        var imgArr = pendingImgs.get(m.path);
        if (imgArr) {
          pendingImgs.delete(m.path);
          for (var ii = 0; ii < imgArr.length; ii++) imgArr[ii].src = m.dataUrl;
        }
        break;
      case 'imageFail':
        var missArr = pendingImgs.get(m.path);
        if (missArr) {
          pendingImgs.delete(m.path);
          requestedImgs.delete(m.path);
          for (var jj = 0; jj < missArr.length; jj++) {
            missArr[jj].dataset.fallback = '1';
            missArr[jj].dispatchEvent(new Event('error'));
          }
        }
        break;
      case 'noteList':
        chromeNotes = m.items || [];
        chromeArch = m.arch || [];
        if (m.dir) setSideDir(m.dir);
        // 已经被删掉 / 归档掉的笔记，从选中集合里剔掉
        var alive = {};
        chromeNotes.concat(chromeArch).forEach(function (n) { alive[n.p] = true; });
        for (var kk in noteSel) if (!alive[kk]) delete noteSel[kk];
        renderNoteList();
        // 笔记刚存过，正文可能变了，顺手重扫一遍
        var kb = byId('side-kw');
        if (kb && kb.value.trim()) searchBodySoon(kb.value);
        break;
      case 'tabsList':
        chromeTabs = m.items || [];
        renderTabStrip();
        if (pendingJump) requestAnimationFrame(flushJump);
        requestBacklinks();
        break;
      case 'searchResult': {
        // 只认当前关键字的结果，打字太快时旧结果直接丢
        var box2 = byId('side-search');
        var now = (box2 && !box2.hidden && byId('side-kw')) ? byId('side-kw').value.trim().toLowerCase() : '';
        if (now !== String(m.kw || '').toLowerCase()) break;
        var set = {};
        var known = {};
        chromeNotes.concat(chromeArch).forEach(function (n) { known[n.p] = true; });
        searchExtra = [];
        (m.items || []).forEach(function (n) {
          if (!n || !n.p) return;
          set[n.p] = true;
          if (!known[n.p]) searchExtra.push(n);
        });
        searchHits = set;
        searchKw = now;
        renderNoteList();
        break;
      }
    }
  });
}

// ---------------------------------------------------------------- 外层界面（侧栏 / 顶栏 / 标签条 / 底栏）

var chromeNotes = [];
var chromeArch = [];
var chromeTabs = [];
var chromeDir = '';
var chromeTitle = '未命名';
var chromeDirty = false;

var searchHits = null;      // 正文命中的笔记路径集合（由宿主扫盘后回传）
var searchExtra = [];       // 命中但不在「最近 80 篇」里的（老笔记也能搜到）
var searchKw = '';          // 上面这份结果对应的关键字
var searchSeq = 0;
var searchTimer = 0;

// 边打字边搜：先用标题/预览即时过滤，再让宿主去扫正文，结果回来补上
function searchBodySoon(val) {
  var kw = String(val || '').trim();
  if (searchTimer) clearTimeout(searchTimer);
  if (!kw) {
    searchTimer = 0;
    searchHits = null;
    searchExtra = [];
    searchKw = '';
    return;
  }
  searchTimer = setTimeout(function () {
    searchTimer = 0;
    searchSeq += 1;
    searchKw = kw.toLowerCase();
    post({ type: 'searchNotes', kw: kw, seq: searchSeq });
  }, 180);
}

var noteSel = Object.create(null);   // 批量模式下选中的笔记路径
var batchMode = false;
var archOpen = false;                // 「归档」那一组默认折起来
var noteMenuEl = null;

function byId(id) { return document.getElementById(id); }

function setSideDir(dir) {
  chromeDir = dir || '';
  var el = byId('side-dir');
  if (el) el.textContent = chromeDir.replace(/[\\/]$/, '').split(/[\\/]/).pop() || '本地笔记';
}

function renderNoteList() {
  var box = byId('side-search');
  var kw = (box && !box.hidden && byId('side-kw')) ? byId('side-kw').value.trim().toLowerCase() : '';
  function hit(n) {
    if (!kw) return true;
    if (String(n.n || '').toLowerCase().indexOf(kw) >= 0) return true;
    if (previewOfText(n.v).toLowerCase().indexOf(kw) >= 0) return true;
    return !!(searchHits && searchHits[n.p]);
  }

  var arr = chromeNotes.filter(hit);
  var pins = arr.filter(function (n) { return n.pin; });
  var rest = arr.filter(function (n) { return !n.pin; });
  // 正文命中、但不在最近列表里的老笔记，补在后面
  if (kw && searchExtra.length) {
    var seen = Object.create(null);
    chromeNotes.concat(chromeArch).forEach(function (n) { seen[n.p] = true; });
    searchExtra.forEach(function (n) {
      if (!seen[n.p] && searchHits && searchHits[n.p]) rest.push(n);
    });
  }
  var arch = chromeArch.filter(hit);

  // 置顶组：有置顶才出现，条数不吃「最近」的额度
  var gp = byId('grp-pin');
  var pl = byId('pin-list');
  if (gp) gp.hidden = !pins.length;
  if (pl) {
    pl.hidden = !pins.length;
    fillNoteList(pl, pins, 'pin', '');
  }
  var pc = byId('pin-count');
  if (pc) pc.textContent = pins.length;

  // 最近组
  var cnt = byId('side-count');
  if (cnt) cnt.textContent = rest.length;
  fillNoteList(byId('side-list'), rest, 'recent',
    (!rest.length && !pins.length) ? (kw ? '没有匹配的笔记' : '笔记目录为空') : '');

  // 归档组：默认折叠，点标题展开
  var ga = byId('grp-arch');
  var al = byId('arch-list');
  if (ga) ga.hidden = !arch.length;
  if (al) {
    al.hidden = !arch.length || !archOpen;
    fillNoteList(al, arch, 'arch', '');
  }
  var ac = byId('arch-count');
  if (ac) ac.textContent = arch.length;

  var ab = byId('btn-arch');
  if (ab) ab.classList.toggle('on', archOpen);
  var cv = byId('arch-cv');
  if (cv) cv.textContent = archOpen ? '\uE70D' : '\uE76C';

  updateBatchUI();
}

function fillNoteList(listEl, arr, kind, emptyText) {
  if (!listEl) return;
  listEl.innerHTML = '';
  if (!arr.length) {
    if (emptyText) {
      var empty = document.createElement('div');
      empty.className = 'note-empty';
      empty.textContent = emptyText;
      listEl.appendChild(empty);
    }
    return;
  }
  var frag = document.createDocumentFragment();
  arr.forEach(function (n) { frag.appendChild(makeNoteRow(n, kind)); });
  listEl.appendChild(frag);
}

/// 一行笔记。悬停右侧浮出「置顶 / 更多」，右键也能出菜单；批量模式下点一下是勾选。
function makeNoteRow(n, kind) {
  var el = document.createElement('div');
  var cur = n.p && n.p === activeNotePath();
  el.className = 'note-item' + (batchMode ? ' batch' : '') +
    (noteSel[n.p] ? ' on' : '') + (kind === 'pin' ? ' pinned' : '') + (cur ? ' current' : '');
  el.title = (n.n || '') + (n.m ? ' · ' + n.m : '');
  el.setAttribute('data-path', n.p || '');

  if (batchMode) {
    var ck = document.createElement('span');
    ck.className = 'note-check';
    el.appendChild(ck);
  }

  var ic = document.createElement('span');
  ic.className = 'ic icon';
  ic.textContent = kind === 'pin' ? '\uE718' : (kind === 'arch' ? '\uE7B8' : '\uE8A5');
  el.appendChild(ic);

  var tx = document.createElement('span');
  tx.className = 'tx';
  tx.textContent = labelFromPreview(n.n, n.v);
  el.appendChild(tx);

  var acts = document.createElement('span');
  acts.className = 'acts';

  var b1 = document.createElement('button');
  b1.type = 'button';
  b1.className = 'act-btn' + (kind === 'pin' ? ' pin-on' : '');
  b1.title = kind === 'arch' ? '恢复到最近' : (kind === 'pin' ? '取消置顶' : '置顶');
  b1.innerHTML = '<span class="icon">' + (kind === 'arch' ? '\uE7A7' : '\uE718') + '</span>';
  b1.addEventListener('click', function (ev) {
    ev.stopPropagation();
    if (kind === 'arch') noteAction('restore', [n.p]);
    else noteAction(kind === 'pin' ? 'unpin' : 'pin', [n.p]);
  });
  acts.appendChild(b1);

  var b2 = document.createElement('button');
  b2.type = 'button';
  b2.className = 'act-btn';
  b2.title = '更多';
  b2.innerHTML = '<span class="icon">\uE712</span>';
  b2.addEventListener('click', function (ev) {
    ev.stopPropagation();
    var r = b2.getBoundingClientRect();
    showNoteMenu(n, kind, r.right - 130, r.bottom + 4);
  });
  acts.appendChild(b2);
  el.appendChild(acts);

  el.addEventListener('click', function () {
    if (batchMode) {
      if (noteSel[n.p]) delete noteSel[n.p]; else noteSel[n.p] = true;
      el.classList.toggle('on', !!noteSel[n.p]);
      updateBatchUI();
      return;
    }
    // 侧栏正在搜：点进来的这条要跳到正文里第一处命中
    var box = byId('side-search');
    var kwNow = (box && !box.hidden && byId('side-kw')) ? byId('side-kw').value.trim() : '';
    armJump(kwNow, n.p);
    post({ type: 'openNote', path: n.p });
  });

  return el;
}

/// 右键落在侧栏某行上：按路径找回这条笔记，弹出置顶/归档/删除
function openRowMenu(rowEl, x, y) {
  var p = rowEl.getAttribute('data-path') || '';
  var all = chromeNotes.concat(chromeArch);
  var n = null;
  for (var i = 0; i < all.length; i++) {
    if (all[i].p === p) { n = all[i]; break; }
  }
  if (!n) return;
  var kind = chromeArch.some(function (a) { return a.p === p; }) ? 'arch' : (n.pin ? 'pin' : 'recent');
  showNoteMenu(n, kind, x, y);
}

function noteAction(op, paths) {
  if (!paths || !paths.length) return;
  post({ type: 'noteAction', op: op, paths: paths });
}

function selectedPaths() {
  return Object.keys(noteSel).filter(function (k) { return noteSel[k]; });
}

function updateBatchUI() {
  var btn = byId('btn-batch');
  if (btn) {
    btn.classList.toggle('on', batchMode);
    btn.textContent = batchMode ? '完成' : '批量';
    btn.title = batchMode ? '退出批量选择' : '批量选择笔记';
  }
  var bar = byId('batch-bar');
  if (bar) bar.hidden = !batchMode;
  var el = byId('batch-n');
  if (el) {
    var n = selectedPaths().length;
    el.textContent = n ? ('已选 ' + n + ' 篇') : '点笔记勾选';
  }
}

function setBatchMode(on) {
  batchMode = !!on;
  if (!batchMode) noteSel = Object.create(null);
  renderNoteList();
}

// ---- 单条操作的小菜单（右键 /「更多」）
function closeNoteMenu() {
  if (noteMenuEl && noteMenuEl.parentNode) noteMenuEl.parentNode.removeChild(noteMenuEl);
  noteMenuEl = null;
}

function showNoteMenu(n, kind, x, y) {
  closeNoteMenu();
  hideMarkMenu();
  var items;
  if (kind === 'arch') {
    items = [['rename', '重命名'], ['restore', '恢复到最近'], ['delete', '删除', 'danger']];
  } else {
    items = [['rename', '重命名'], [n.pin ? 'unpin' : 'pin', n.pin ? '取消置顶' : '置顶'], ['archive', '归档'], ['delete', '删除', 'danger']];
  }
  items.push(['batch', '批量选择…']);

  var m = document.createElement('div');
  m.className = 'note-menu';
  items.forEach(function (it) {
    var b = document.createElement('button');
    b.type = 'button';
    b.className = 'nm-item' + (it[2] ? ' ' + it[2] : '');
    b.textContent = it[1];
    b.addEventListener('mousedown', function (ev) {
      ev.preventDefault();
      ev.stopPropagation();
      closeNoteMenu();
      if (it[0] === 'batch') {
        setBatchMode(true);
        if (!noteSel[n.p]) { noteSel[n.p] = true; renderNoteList(); }
        return;
      }
      if (it[0] === 'rename') {
        post({ type: 'renameNote', path: n.p });
        return;
      }
      noteAction(it[0], [n.p]);
    });
    m.appendChild(b);
  });
  document.body.appendChild(m);

  var w = m.offsetWidth, h = m.offsetHeight;
  m.style.left = Math.min(Math.max(6, x), Math.max(6, window.innerWidth - w - 6)) + 'px';
  m.style.top = Math.min(Math.max(6, y), Math.max(6, window.innerHeight - h - 6)) + 'px';
  noteMenuEl = m;
}

document.addEventListener('mousedown', function (e) {
  if (!noteMenuEl) return;
  if (noteMenuEl.contains(e.target)) return;
  closeNoteMenu();
}, true);

document.addEventListener('keydown', function (e) {
  if (e.key === 'Escape') closeNoteMenu();
}, true);

function baseName(p) {
  if (!p) return '';
  var parts = String(p).split(/[\\/]/);
  return parts[parts.length - 1] || '';
}

/// 正文预览：第一行有内容的文字，去掉 # > - 这些前缀，超过 10 字截断加省略号。
/// 图片行、空行跳过；标题栏、标签胶囊、侧栏列表都用它。
/// 正文预览：第一行有内容的文字，去掉 # > - 这些前缀。
/// 长度不硬截断，交给 CSS 的 text-overflow 按实际宽度收尾——侧栏拉宽了就自动多显示几个字。
/// 只留一个很大的上限（80 字）防止把整段长文塞进 DOM。
function previewLines(lines, limit) {
  var cap = limit || 80;
  for (var k = 0; k < lines.length; k++) {
    var line = String(lines[k] || '').trim();
    if (!line) continue;
    if (line.indexOf('![') === 0) continue;      // 图片引用行不当预览
    line = line.replace(/^[#>\-*+]+/, '').replace(/\s+/g, ' ').trim();
    if (!line) continue;
    return line.length > cap ? line.slice(0, cap) + '…' : line;
  }
  return '';
}

function previewOfText(text, limit) {
  return previewLines(String(text || '').split(/\r?\n/), limit);
}

function docPreview(id, limit) {
  var st = (id && states.get(id)) || (view && view.state);
  if (!st || !st.doc) return '';
  var maxLine = Math.min(st.doc.lines, 40);
  var rows = [];
  for (var i = 1; i <= maxLine; i++) rows.push(st.doc.line(i).text);
  return previewLines(rows, limit);
}

// 文件名只是日期时间戳（20261130-095055）时，用正文开头代替，更好认
/// 纯日期时间戳文件名（含 20261105-101345-2 这种重名后缀）才换成正文预览
function isDateName(name) {
  return /^\d{8}([-_]\d{4,6})?([-_]\d+)?$/.test(String(name).replace(/\.(md|markdown|mdown|mkd|txt)$/i, ''));
}

function labelFor(id, fileName) {
  var pv = docPreview(id);
  var bare = String(fileName || '').replace(/\.(md|markdown|mdown|mkd|txt)$/i, '');
  if (!bare) return pv || '未命名';
  if (isDateName(bare) && pv) return pv;
  return bare;
}

/// 侧栏用：宿主只给了文件名和文件开头一段文字，没有编辑器状态
function labelFromPreview(fileName, previewText) {
  var pv = previewOfText(previewText);
  var bare = String(fileName || '').replace(/\.(md|markdown|mdown|mkd|txt)$/i, '');
  if (!bare) return pv || '未命名';
  if (isDateName(bare)) return pv || '空白笔记';
  return bare;
}

function activeFileName() {
  for (var i = 0; i < chromeTabs.length; i++) {
    if (chromeTabs[i].i === activeId) return baseName(chromeTabs[i].p);
  }
  return '';
}

/// 每次正文变化后只改文字，不重建 DOM，免得胶囊条闪一下、鼠标悬停断开
function refreshActiveLabel() {
  if (!activeId) return;
  var label = labelFor(activeId, activeFileName());
  var pill = document.querySelector('.tab-pill.active .tx');
  if (pill) pill.textContent = label || '未命名';
  var t = byId('tb-title');
  if (t) t.textContent = label || '未命名';
}

function renderTabStrip() {
  var bar = byId('tabstrip');
  if (!bar) return;
  if (!chromeTabs.length) { bar.style.display = 'none'; return; }
  bar.style.display = 'flex';
  bar.innerHTML = '';
  chromeTabs.forEach(function (t) {
    var el = document.createElement('div');
    el.className = 'tab-pill' + (t.a ? ' active' : '');
    el.title = t.p || t.t || '';
    if (t.d) {
      var dot = document.createElement('span');
      dot.className = 'dot';
      el.appendChild(dot);
    }
    var tx = document.createElement('span');
    tx.className = 'tx';
    tx.textContent = labelFor(t.i, baseName(t.p)) || '未命名';
    el.appendChild(tx);
    var x = document.createElement('button');
    x.className = 'x';
    x.textContent = '\u00D7';
    x.title = '关闭';
    x.addEventListener('click', function (e) {
      e.stopPropagation();
      post({ type: 'closeTabById', id: t.i });
    });
    el.appendChild(x);
    el.addEventListener('click', function () {
      post({ type: 'activateTabById', id: t.i });
    });
    bar.appendChild(el);
  });
  var chip = byId('chip-tabs');
  if (chip) chip.textContent = chromeTabs.length + ' 个标签';
  refreshActiveLabel();
  // 标签换了，侧栏里「当前这篇」的高亮也要跟着走
  renderNoteList();
}

/// 当前编辑器里显示的是哪篇笔记（按激活标签的文件路径认）
function activeNotePath() {
  for (var i = 0; i < chromeTabs.length; i++) {
    if (chromeTabs[i].i === activeId) return chromeTabs[i].p || '';
  }
  return '';
}

function setChromeTitle(title, dirty) {
  if (title) chromeTitle = title;
  chromeDirty = !!dirty;
  var t = byId('tb-title');
  if (t) t.textContent = chromeTitle || '未命名';
  var b = byId('btn-new-tab');
  if (b) b.title = '新建标签';
  setSavedFlag(!chromeDirty);
}

function setSavedFlag(saved) {
  var chip = byId('chip-save');
  if (!chip) return;
  chip.textContent = saved ? '已保存' : '未保存';
  chip.style.color = saved ? '' : '#9A6A00';
}

function updateSub(chars, lines) {
  var el = byId('tb-sub');
  if (!el) return;
  el.textContent = chars + ' 字符 · ' + lines + ' 行';
}

/// 在光标处插入一行（日期/星期/天气这类），插完光标落到下一行，接着写正文
function insertLineAtCursor(text, blank) {
  if (!view || !text) return false;
  var sel = view.state.selection.main;
  var from = sel.to;
  var before = from > 0 ? view.state.doc.sliceString(from - 1, from) : '';
  var ins = (before && before !== '\n' ? '\n' : '') + text + (blank ? '\n\n' : '\n');
  view.dispatch({
    changes: { from: from, to: from, insert: ins },
    selection: { anchor: from + ins.length },
    scrollIntoView: true
  });
  view.focus();
  return true;
}

/// 给选中的每一行加 1. 2. 3. 序号；整段已经有编号时再按一次就是取消。
/// mode: 'toggle'（默认，有编号就去掉）| 'on'（总是加/重排）| 'off'（总是去掉）
const NUM_PREFIX = /^(\s*)(\d+)([.、)])\s+/;

function numberSelectedLines(mode) {
  if (!view) return false;
  const st = view.state;
  const sel = st.selection.main;
  const a = st.doc.lineAt(sel.from).number;
  const b = st.doc.lineAt(sel.to).number;

  const rows = [];
  for (let n = a; n <= b; n++) {
    const ln = st.doc.line(n);
    if (!ln.text.trim()) continue;      // 空行不编号，也不占号
    rows.push(ln);
  }
  if (!rows.length) return false;

  const allNumbered = rows.every(function (ln) { return NUM_PREFIX.test(ln.text); });
  const doRemove = mode === 'off' || (mode !== 'on' && allNumbered);

  const changes = [];
  let i = 0;
  rows.forEach(function (ln) {
    const m = NUM_PREFIX.exec(ln.text);
    if (doRemove) {
      if (m) changes.push({ from: ln.from, to: ln.from + m[0].length, insert: m[1] });
    } else {
      i++;
      if (m) {
        // 已有编号：换成这次的新序号，不影响缩进
        changes.push({ from: ln.from, to: ln.from + m[0].length, insert: m[1] + i + '. ' });
      } else {
        const ind = /^(\s*)/.exec(ln.text)[1];
        changes.push({ from: ln.from, to: ln.from + ind.length, insert: ind + i + '. ' });
      }
    }
  });
  if (!changes.length) return false;
  view.dispatch({ changes: changes });
  view.focus();
  return true;
}

/// 侧栏与正文之间的拖拽分隔条。宽度存 localStorage，下次打开还记着；双击回到 238。
function initSplitter() {
  var sp = byId('splitter');
  var side = byId('side');
  if (!sp || !side) return;

  var MIN = 170, MAX = 460, DEF = 238;

  function setW(w) {
    w = Math.round(Math.max(MIN, Math.min(MAX, w)));
    side.style.width = w + 'px';
    side.style.flex = '0 0 ' + w + 'px';
    return w;
  }

  function save(w) {
    try { localStorage.setItem('memopad.sideW', String(w)); } catch (e) { }
  }

  var init = 0;
  try { init = parseInt(localStorage.getItem('memopad.sideW') || '0', 10) || 0; } catch (e) { }
  if (init >= MIN) setW(init);

  var down = false, sx = 0, base = 0, k = 1;

  sp.addEventListener('pointerdown', function (e) {
    if (e.button !== 0) return;
    down = true;
    sp.classList.add('dragging');
    document.body.classList.add('resizing');
    sx = e.clientX;
    base = parseInt(side.style.width, 10) || DEF;
    // 界面有缩放时，鼠标移动的屏幕像素和排版像素不是 1:1，按实测宽度换算
    var rect = side.getBoundingClientRect();
    k = rect.width > 0 ? base / rect.width : 1;
    try { sp.setPointerCapture(e.pointerId); } catch (err) { }
    e.preventDefault();
  });

  sp.addEventListener('pointermove', function (e) {
    if (!down) return;
    setW(base + (e.clientX - sx) * k);
  });

  function up() {
    if (!down) return;
    down = false;
    sp.classList.remove('dragging');
    document.body.classList.remove('resizing');
    save(parseInt(side.style.width, 10) || DEF);
  }
  sp.addEventListener('pointerup', up);
  sp.addEventListener('pointercancel', up);

  sp.addEventListener('dblclick', function () {
    save(setW(DEF));
  });
}

function initChrome() {
  var side = byId('side');
  var col = byId('btn-collapse');
  // 收起时要按「当前实际宽度」往外挪，不能写死 238——拖宽过之后写死就会留一条边露在外面
  if (col) col.addEventListener('click', function () {
    if (!side) return;
    if (side.classList.contains('collapsed')) {
      side.classList.remove('collapsed');
      side.style.marginLeft = '';
    } else {
      side.style.marginLeft = '-' + (side.offsetWidth + 1) + 'px';
      side.classList.add('collapsed');
    }
  });

  initSplitter();

  var ssBtn = byId('btn-side-search');
  var ssBox = byId('side-search');
  if (ssBtn && ssBox) {
    ssBtn.addEventListener('click', function () {
      ssBox.hidden = !ssBox.hidden;
      if (!ssBox.hidden) {
        var k = byId('side-kw');
        if (k) { k.focus(); if (k.value.trim()) searchBodySoon(k.value); }
        renderNoteList();
      }
    });
  }
  var kw = byId('side-kw');
  if (kw) kw.addEventListener('input', function () {
    searchBodySoon(kw.value);
    renderNoteList();
  });

  // 批量 / 归档 / 浮出的操作条
  var bbtn = byId('btn-batch');
  if (bbtn) bbtn.addEventListener('click', function () {
    if (batchMode) { setBatchMode(false); return; }
    setBatchMode(true);
  });

  var abtn = byId('btn-arch');
  if (abtn) abtn.addEventListener('click', function () {
    archOpen = !archOpen;
    renderNoteList();
  });

  var bar = byId('batch-bar');
  if (bar) bar.addEventListener('click', function (ev) {
    var t = ev.target;
    var act = (t && t.getAttribute) ? t.getAttribute('data-batch') : null;
    if (!act) return;
    if (act === 'cancel') { setBatchMode(false); return; }
    var paths = selectedPaths();
    if (!paths.length) return;
    noteAction(act, paths);
    if (act === 'archive' || act === 'delete') setBatchMode(false);
  });

  // 列表一滚，单条菜单就失去参照，直接收起
  ['side-list', 'pin-list', 'arch-list'].forEach(function (id) {
    var el = byId(id);
    if (el) el.addEventListener('scroll', closeNoteMenu);
  });

  var navMap = {
    new: 'newNote',
    list: 'showNoteList',
    recent: 'listNotes',
    insert: 'insertImage',
    font: 'fontDialog',
    help: 'showHelp'
  };
  Array.prototype.forEach.call(document.querySelectorAll('.nav-item'), function (btn) {
    btn.addEventListener('click', function () {
      var act = navMap[btn.getAttribute('data-nav')];
      if (act) post({ type: act });
    });
  });

  var nn = byId('btn-new-note');
  if (nn) nn.addEventListener('click', function () { post({ type: 'newNote' }); });
  var delNote = byId('btn-del-note');
  if (delNote) delNote.addEventListener('click', function () { post({ type: 'deleteActive' }); });
  var nt = byId('btn-new-tab');
  if (nt) nt.addEventListener('click', function () { post({ type: 'newNote' }); });
  var more = byId('btn-more');
  if (more) more.addEventListener('click', function (e) {
    post({ type: 'menu', x: Math.round(e.clientX), y: Math.round(e.clientY) });
  });
  var set = byId('btn-side-set');
  if (set) set.addEventListener('click', function (e) {
    post({ type: 'menu', x: Math.round(e.clientX), y: Math.round(e.clientY) });
  });

  var dockImg = byId('dock-img');
  if (dockImg) dockImg.addEventListener('click', function () { post({ type: 'insertImage' }); });
  var chipDir = byId('chip-dir');
  if (chipDir) chipDir.addEventListener('click', function () { post({ type: 'showNoteList' }); });
  var chipFont = byId('chip-font');
  if (chipFont) chipFont.addEventListener('click', function () { post({ type: 'fontDialog' }); });
  var chipZoom = byId('chip-zoom');
  if (chipZoom) chipZoom.addEventListener('click', function () { window.memo.zoomTo(100); });

  var q = byId('quick');
  if (q) q.addEventListener('keydown', function (e) {
    if (e.key !== 'Enter') return;
    e.preventDefault();
    var txt = q.value;
    if (!txt.trim() || !view) return;
    var end = view.state.doc.length;
    var prefix = '';
    if (end > 0) {
      var last = view.state.doc.toString().charAt(end - 1);
      if (last !== '\n') prefix = '\n';
    }
    view.dispatch({
      changes: { from: end, insert: prefix + txt + '\n' },
      selection: { anchor: end + prefix.length + txt.length + 1 }
    });
    q.value = '';
    view.focus();
  });
}

initChrome();

post({ type: 'boot' });
