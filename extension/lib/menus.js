import "../localization.js";
const L = globalThis.TDownloaderLocale;
// Sağ tık menüsü (Türkçe).
import * as native from "./native.js";
import { sendDownload, addBypass } from "./capture.js";
import { DEFAULT_SETTINGS, extOf } from "./protocol.js";

const DOWNLOADABLE_EXTS = new Set(DEFAULT_SETTINGS.fileTypes.map((e) => e.toLowerCase()));
export function isDownloadableLink(url, hasDownloadAttr = false) {
  if (hasDownloadAttr) return true;
  const ext = extOf(url);
  return !!ext && DOWNLOADABLE_EXTS.has(ext);
}

export const BATCH = 10;
const ITEMS = () => [
  { id: "td-link", title: L.t("ExtDownload"), contexts: ["link"] },
  { id: "td-page", title: L.t("ExtAllLinks"), contexts: ["page"] },
  { id: "td-selection", title: L.t("ExtSelectedLinks"), contexts: ["selection"] },
  { id: "td-media", title: L.t("ExtVideoDownload"), contexts: ["video", "audio"] },
];

let menuCreating = false;
let menuDirty = false;
export function createMenus() {
  if (menuCreating) {
    menuDirty = true;
    return;
  }
  menuCreating = true;
  chrome.contextMenus.removeAll(() => {
    void chrome.runtime.lastError;
    const list = ITEMS();
    let left = list.length;
    const done = () => {
      void chrome.runtime.lastError;
      if (--left > 0) return;
      menuCreating = false;
      if (menuDirty) {
        menuDirty = false;
        createMenus();
      }
    };
    if (left === 0) {
      menuCreating = false;
      if (menuDirty) { menuDirty = false; createMenus(); }
      return;
    }
    for (const it of list) chrome.contextMenus.create(it, done);
  });
}

async function queueUrl(url, referrer) {
  if (!/^https?:/i.test(url || "")) return;
  // Host yoksa sessizce tarayıcıya bırak (yedek indirme yakalanmasın diye bypass).
  if (!native.isConnected()) {
    native.connect();
    if (!native.isConnected()) { addBypass(url); try { await chrome.downloads.download({ url }); } catch { /* yut */ } return; }
  }
  const ok = await sendDownload({ url, referrer, explicit: true });
  if (!ok) { addBypass(url); try { await chrome.downloads.download({ url }); } catch { /* yut */ } }
}

async function collectLinks(tabId, frameId, selectionOnly) {
  try {
    const r = await chrome.tabs.sendMessage(tabId, { kind: "collectLinks", selectionOnly }, { frameId });
    return { urls: r?.urls || [], downloadUrls: r?.downloadUrls || [] };
  } catch { return { urls: [], downloadUrls: [] }; }
}

export async function onMenuClick(info, tab) {
  const referrer = info.pageUrl || tab?.url || "";
  switch (info.menuItemId) {
    case "td-link": return queueUrl(info.linkUrl, referrer);
    case "td-media": return queueUrl(info.srcUrl, referrer);
    case "td-page":
    case "td-selection": {
      if (!tab?.id) return;
      const sel = info.menuItemId === "td-selection";
      const collected = await collectLinks(tab.id, sel ? info.frameId ?? 0 : 0, sel);
      const dlSet = new Set(collected.downloadUrls);
      const urls = sel ? collected.urls : collected.urls.filter((u) => isDownloadableLink(u, dlSet.has(u)));
      // Seri bekleme yok: App yanıtı onay penceresini beklemez; yine de en fazla BATCH istek eşzamanlı gider.
      for (let i = 0; i < urls.length; i += BATCH) await Promise.all(urls.slice(i, i + BATCH).map((u) => queueUrl(u, referrer)));
    }
  }
}
