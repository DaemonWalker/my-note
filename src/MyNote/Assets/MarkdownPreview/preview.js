(function () {
    'use strict';

    var currentTabId = '';
    var suppressScrollUntil = 0;
    var scrollReportTimer = null;
    var copyTimers = typeof WeakMap !== 'undefined' ? new WeakMap() : null;

    function sendToHost(obj) {
        try {
            var payload = JSON.stringify(obj);
            if (typeof window.invokeCSharpAction === 'function') {
                window.invokeCSharpAction(payload);
            } else if (window.chrome && window.chrome.webview && typeof window.chrome.webview.postMessage === 'function') {
                window.chrome.webview.postMessage(payload);
            } else if (window.webkit && window.webkit.messageHandlers && window.webkit.messageHandlers.postAvWebViewMessage) {
                window.webkit.messageHandlers.postAvWebViewMessage.postMessage(payload);
            }
        } catch (_) {
        }
    }

    function closestFrom(target, selector) {
        var node = target;
        if (node && node.nodeType === 3) node = node.parentNode;
        return node && node.closest ? node.closest(selector) : null;
    }

    document.addEventListener('click', function (e) {
        var copyButton = closestFrom(e.target, 'button.copy-code');
        if (copyButton) {
            e.preventDefault();
            e.stopPropagation();
            var block = copyButton.closest('.code-block');
            var codeEl = block ? block.querySelector('pre code') : null;
            var text = codeEl ? (codeEl.textContent || '') : '';
            if (text.length <= 200000) {
                sendToHost({ type: 'copyCode', code: text });
            }
            copyButton.textContent = '已复制';
            var timer = setTimeout(function () {
                if (copyButton.isConnected !== false) copyButton.textContent = '复制代码';
            }, 1500);
            if (copyTimers) {
                var oldTimer = copyTimers.get(copyButton);
                if (oldTimer) clearTimeout(oldTimer);
                copyTimers.set(copyButton, timer);
            }
            return;
        }

        var link = closestFrom(e.target, 'a');
        if (link) {
            e.preventDefault();
            e.stopPropagation();
            var rawHref = link.getAttribute('href');
            var label = (link.textContent || '').trim();
            if (label.length > 80) label = label.slice(0, 80);
            sendToHost({ type: 'openLink', href: rawHref === null ? '' : rawHref, label: label });
        }
    }, true);

    var isMac = /Mac|iPhone|iPad/.test((navigator.platform || '') + ' ' + (navigator.userAgent || ''));

    document.addEventListener('keydown', function (e) {
        var primaryDown = isMac ? (e.metaKey && !e.ctrlKey) : (e.ctrlKey && !e.metaKey);
        if (!primaryDown || e.altKey || e.shiftKey) return;
        var key = (e.key || '').toLowerCase();
        var action = null;
        if (key === 'e') action = 'togglePreview';
        else if (key === 's') action = 'save';
        else if (key === 'b') action = 'toggleLeftPanel';
        if (!action) return;
        e.preventDefault();
        e.stopPropagation();
        if (e.repeat) return;
        sendToHost({ type: 'shortcut', action: action });
    }, true);

    window.addEventListener('scroll', function () {
        if (Date.now() < suppressScrollUntil) return;
        if (scrollReportTimer) clearTimeout(scrollReportTimer);
        scrollReportTimer = setTimeout(function () {
            scrollReportTimer = null;
            var top = window.scrollY || (document.documentElement && document.documentElement.scrollTop) || 0;
            sendToHost({ type: 'scroll', scrollTop: top, tabId: currentTabId });
        }, 180);
    }, { passive: true });

    document.addEventListener('error', function (e) {
        var img = e.target;
        if (!img || img.tagName !== 'IMG' || img.getAttribute('data-mynote-failed') === '1') return;
        img.setAttribute('data-mynote-failed', '1');
        var alt = img.getAttribute('alt') || '';
        var span = document.createElement('span');
        span.className = 'image-placeholder';
        span.textContent = alt ? ('[图片无法加载] ' + alt) : '[图片无法加载或格式不支持]';
        if (img.parentNode) img.parentNode.replaceChild(span, img);
    }, true);

    window.mynotePreview = {
        version: '1',
        updateBody: function (html, scrollTop, tabId) {
            currentTabId = typeof tabId === 'string' ? tabId : '';
            var targetScroll = (typeof scrollTop === 'number' && isFinite(scrollTop)) ? Math.max(0, scrollTop) : (window.scrollY || 0);
            var content = document.getElementById('content');
            if (!content) return false;
            content.innerHTML = typeof html === 'string' ? html : '';
            if (window.hljs && typeof window.hljs.highlightElement === 'function') {
                var blocks = content.querySelectorAll('pre code');
                for (var i = 0; i < blocks.length; i++) {
                    try {
                        var cls = (blocks[i].className || '').match(/language-([A-Za-z0-9_+#.-]+)/);
                        var lang = cls ? cls[1].toLowerCase() : '';
                        if (lang && lang !== 'text' && typeof window.hljs.getLanguage === 'function' && window.hljs.getLanguage(lang)) {
                            window.hljs.highlightElement(blocks[i]);
                        }
                    } catch (_) { }
                }
            }
            suppressScrollUntil = Date.now() + 200;
            requestAnimationFrame(function () {
                var maxScroll = Math.max(0, (document.documentElement.scrollHeight || 0) - (window.innerHeight || 0));
                window.scrollTo(0, Math.min(targetScroll, maxScroll));
            });
            return true;
        },
        refreshImages: function (version) {
            var imgs = document.querySelectorAll('img[data-mynote-img="1"]');
            for (var i = 0; i < imgs.length; i++) {
                try {
                    var raw = imgs[i].getAttribute('src');
                    if (!raw) continue;
                    var u = new URL(raw, window.location.href);
                    u.searchParams.set('iv', String(version));
                    imgs[i].setAttribute('src', u.pathname + '?' + u.searchParams.toString());
                } catch (_) { }
            }
            return imgs.length;
        },
        getScrollTop: function () {
            return window.scrollY || 0;
        }
    };
})();
