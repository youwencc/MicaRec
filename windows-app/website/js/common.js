// ─────────────────────────────────────────────────────────────
// MicaRec 官网公共页头/页尾（全站引用）
// 按当前路径自动识别：语言版本（/en/ 目录）、当前页面（高亮菜单）、
// 中英互链目标，然后注入 #site-nav 与 #site-footer 占位节点。
// 全站导航只需维护这一个文件。
// ─────────────────────────────────────────────────────────────
(function () {
  var seg = location.pathname.split('/').filter(Boolean);
  var file = seg.length && /\.html$/.test(seg[seg.length - 1]) ? seg[seg.length - 1] : 'index.html';
  var page = file.replace(/\.html$/, '');
  var isEn = seg.indexOf('en') !== -1;
  var base = isEn ? '../' : '';   // 中文页与站点资源前缀（英文页回跳用）
  var enBase = isEn ? '' : 'en/'; // 英文页前缀（中文页跳英文用）

  var i18n = isEn ? {
    brand: 'MicaRec',
    features: 'Features', faq: 'FAQ', contact: 'Contact', download: 'Downloads',
    footFaq: 'FAQ', footContact: 'Contact',
    author: 'Author: ', bili: '电脑小百科 (Bilibili)', douyin: '电脑小百科 (Douyin)',
    thanks: 'MicaRec is completely free. If it helps you, a follow or a like on Bilibili / Douyin is the best support you can give the author!',
    copyright: '© 2026 MicaRec'
  } : {
    brand: 'MicaRec · 轻录屏',
    features: '功能', faq: '常见问题', contact: '联系我们', download: '软件下载',
    footFaq: '常见问题', footContact: '联系我们',
    author: '作者：', bili: '电脑小百科（B站）', douyin: '电脑小百科（抖音）',
    thanks: '软件完全免费。如果它对你有帮助，欢迎去 B 站或抖音点个关注、给作品点个赞，这是对作者最大的支持！',
    copyright: '© 2026 MicaRec · 轻录屏'
  };

  // “功能”在首页是页内锚点，其余页跳回首页锚点
  var featuresHref = page === 'index' ? '#features' : base + 'index.html#features';
  function cur(p) { return p === page ? ' class="on"' : ''; }

  var nav = '<nav><div class="wrap">'
    + '<div class="brand"><img src="' + base + 'micarec.png" alt="MicaRec">' + i18n.brand + '</div>'
    + '<div class="navlinks">'
    + '<a href="' + featuresHref + '">' + i18n.features + '</a>'
    + '<a href="faq.html"' + cur('faq') + '>' + i18n.faq + '</a>'
    + '<a href="contact.html"' + cur('contact') + '>' + i18n.contact + '</a>'
    + '<a href="download.html" class="keep">' + i18n.download + '</a>'
    + '<span class="lang-sw">'
    + '<a href="' + base + page + '.html"' + (isEn ? '' : ' class="on"') + '>中</a>'
    + '<a href="' + enBase + page + '.html"' + (isEn ? ' class="on"' : '') + '>EN</a>'
    + '</span>'
    + '</div></div></nav>';

  var footer = '<footer><div class="wrap">'
    + '<div><a href="faq.html">' + i18n.footFaq + '</a> · <a href="contact.html">' + i18n.footContact + '</a></div>'
    + '<div style="margin-top:10px">' + i18n.author
    + '<a href="https://space.bilibili.com/595098830" target="_blank" rel="noopener">' + i18n.bili + '</a>'
    + ' · <a href="https://v.douyin.com/9DHE-6tRfZo/" target="_blank" rel="noopener">' + i18n.douyin + '</a></div>'
    + '<p class="thanks">' + i18n.thanks + '</p>'
    + '<p style="margin-top:14px">' + i18n.copyright + '</p>'
    + '</div></footer>';

  var navHost = document.getElementById('site-nav');
  var footHost = document.getElementById('site-footer');
  if (navHost) navHost.outerHTML = nav;
  if (footHost) footHost.outerHTML = footer;
})();
