(() => {
  const rowId = "codexlink-display-language";
  const selectorId = "codexlink-display-language-choice";
  const sessionKey = "codexlink.displayLanguage";
  const settingsSelector = 'section[aria-label="Settings"],[role="dialog"][aria-label="Settings"],.settings-modal-container';
  const navigationSelector = [
    "new-conversation-button", "settings-button", "automations-button",
    "customizations-button", "history-button", "feeds-button", "concierge-button", "section-header"
  ].map(name => '[data-testid="' + name + '"]').join(",");
  const blockedSelector = [
    "#" + rowId, "pre", "code", "kbd", "input", "textarea", "[contenteditable]",
    '[role="textbox"]', '[translate="no"]', ".prose", ".monaco-editor",
    "[data-markdown-root]", "[data-no-translate]",
    '[data-testid*="account" i]', '[data-testid*="credential" i]', '[data-testid*="sign-in" i]',
    '[data-testid*="message-content" i]', '[data-testid*="conversation-row" i]',
    '[data-testid*="project-name" i]', 'a[href*="accounts.google.com"]'
  ].join(",");
  const controls = 'h1,h2,h3,h4,p,span,button,label,summary,a,[role="tab"],[role="option"],[data-testid^="settings-nav-item-"]';
  const scopeSelector = settingsSelector + "," + navigationSelector;

  window.__codexLinkLanguageMount = function (configuration) {
    if (window.top !== window || location.origin !== configuration.origin || location.pathname !== configuration.path ||
        window.__codexLinkLanguageRuntime) return;
    const translations = new Map();
    const navWords = configuration.vocabulary.navigation;
    const settingsWords = configuration.vocabulary.settings;
    let language = configuration.language === "en" ? "en" : "zh-CN";
    try {
      const saved = sessionStorage.getItem(sessionKey);
      if (saved === "en" || saved === "zh-CN") language = saved;
    } catch {}
    let queued = false;
    let disposed = false;

    function original(node) {
      const change = translations.get(node);
      return change && change.result === node.nodeValue ? change.source : node.nodeValue;
    }

    function heading(element) {
      const walker = document.createTreeWalker(element,NodeFilter.SHOW_TEXT);
      let text = "";
      while (walker.nextNode()) text += original(walker.currentNode);
      return text.trim();
    }

    function restore(node,change) {
      if (node.isConnected && node.nodeValue === change.result) node.nodeValue = change.source;
      translations.delete(node);
    }

    function translate(node,words) {
      let text = original(node);
      if (!text) return;
      const key = text.trim();
      const value = Object.hasOwn(words,key) ? words[key] : undefined;
      if (!value) {
        translations.delete(node);
        return;
      }
      const result = text.replace(key,() => value);
      if (result !== node.nodeValue) node.nodeValue = result;
      translations.set(node,{source:text,result});
    }

    function approvedSettings() {
      for (const panel of document.querySelectorAll(settingsSelector)) {
        const headings = [...panel.querySelectorAll('nav button,[role="tab"],[data-testid^="settings-nav-item-"]')].map(heading);
        if (["General","Application","Appearance"].every(label => headings.includes(label))) return panel;
      }
      return null;
    }

    function appearanceCard(panel) {
      if (!panel) return null;
      for (const card of panel.querySelectorAll(".agy-card")) {
        const section = card.closest(".space-y-2");
        const title = section?.querySelector("h3");
        if (title && panel.contains(title) && heading(title) === "Appearance") return card;
        const rowNames = [...card.querySelectorAll(":scope > div span:first-child")].map(heading);
        if (rowNames.includes("Theme") && rowNames.some(name => /^(Font|Font size)$/i.test(name))) return card;
      }
      return null;
    }

    function collect(container,words,found,settings) {
      if (!container || container.closest(blockedSelector)) return;
      const walker = document.createTreeWalker(container,NodeFilter.SHOW_TEXT);
      while (walker.nextNode()) {
        const node = walker.currentNode;
        const parent = node.parentElement;
        if (!parent || parent.closest(blockedSelector)) continue;
        if (settings) {
          const control = parent.closest(controls);
          if (!control || !container.contains(control)) continue;
        }
        found.set(node,words);
      }
    }

    function updateLanguageRow(card) {
      let row = document.getElementById(rowId);
      if (!card) {
        if (row) row.remove();
        return;
      }
      if (!row) {
        row = document.createElement("div");
        row.id = rowId;
        row.className = "flex items-center justify-between gap-3 px-3 py-2";
        row.style.flexWrap = "wrap";
        const label = document.createElement("label");
        label.htmlFor = selectorId;
        label.className = "text-sm";
        const select = document.createElement("select");
        select.id = selectorId;
        select.className = "agy-select-trigger rounded-md px-2.5 py-1 text-sm";
        select.style.appearance = "auto";
        select.style.maxWidth = "100%";
        for (const [code,caption] of [["zh-CN","简体中文"],["en","English"]]) {
          const option = document.createElement("option");
          option.value = code;
          option.lang = code;
          option.textContent = caption;
          select.appendChild(option);
        }
        select.addEventListener("change", (event) => {
          event.stopPropagation();
          language = select.value === "en" ? "en" : "zh-CN";
          try { sessionStorage.setItem(sessionKey,language); } catch {}
          window.__codexLinkSelectDisplayLanguage?.(language);
          update();
        });
        row.append(label,select);
      }
      const label = row.querySelector("label");
      const select = row.querySelector("select");
      const caption = language === "en" ? "Display language" : "界面语言";
      if (label.textContent !== caption) label.textContent = caption;
      if (select.value !== language) select.value = language;
      if (row.parentElement !== card) card.prepend(row);
    }

    function update() {
      if (disposed) return;
      const panel = approvedSettings();
      const card = appearanceCard(panel);
      const found = new Map();
      if (language === "zh-CN") {
        // The signed-out page can open the original Settings panel.
        if (location.pathname !== "/onboarding") {
          for (const anchor of document.querySelectorAll(navigationSelector)) collect(anchor,navWords,found,false);
        }
        if (panel) {
          const titles = [...panel.querySelectorAll("h1,h2,h3")].map(heading);
          if (card || titles.includes("General") || titles.includes("Appearance")) collect(panel,settingsWords,found,true);
          else for (const nav of panel.querySelectorAll("nav,[data-testid^=settings-nav-item-]"))
            collect(nav,settingsWords,found,false);
        }
      }
      for (const [node,change] of translations) if (!found.has(node)) restore(node,change);
      for (const [node,words] of found) translate(node,words);
      updateLanguageRow(card);
    }

    function touchesScope(record) {
      const element = record.target.nodeType === Node.ELEMENT_NODE ? record.target : record.target.parentElement;
      if (!element || element.closest(blockedSelector)) return false;
      if (record.type === "characterData" && translations.get(record.target)?.result === record.target.nodeValue)
        return false;
      if (element.closest(scopeSelector)) return true;
      return [...record.addedNodes,...record.removedNodes].some(node =>
        node.nodeType === Node.ELEMENT_NODE && (node.matches(scopeSelector) || node.querySelector(scopeSelector)));
    }

    const observer = new MutationObserver(records => {
      if (!queued && records.some(touchesScope)) {
        queued = true;
        queueMicrotask(() => { queued = false; update(); });
      }
    });
    window.__codexLinkLanguageRuntime = {
      dispose() {
        disposed = true;
        observer.disconnect();
        for (const [node,change] of translations) restore(node,change);
        document.getElementById(rowId)?.remove();
        delete window.__codexLinkLanguageRuntime;
      }
    };
    observer.observe(document,{subtree:true,childList:true,characterData:true});
    update();
  };
})();
