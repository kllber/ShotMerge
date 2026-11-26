import { useEffect, useRef, useState } from "react";
import type { CSSProperties } from "react";
import {
  addEventListener,
  call,
  definePlugin,
  removeEventListener,
  routerHook,
  toaster,
} from "@decky/api";
import {
  ButtonItem,
  ConfirmModal,
  Navigation,
  PanelSection,
  PanelSectionRow,
  showModal,
  staticClasses,
} from "@decky/ui";
import { FullPanel, PANEL_PATH } from "./fullpanel";
import { AlbumPanel, ALBUM_PATH } from "./album";
import { PLUGIN_ICON_WHITE } from "./icons";

const PLUGIN_ICON_STYLE: CSSProperties = {
  width: "1em",
  height: "1em",
  maxWidth: "1em",
  maxHeight: "1em",
  display: "block",
  flex: "0 0 1em",
  lineHeight: 0,
  backgroundColor: "currentColor",
  WebkitMaskImage: `url(${PLUGIN_ICON_WHITE})`,
  WebkitMaskSize: "contain",
  WebkitMaskRepeat: "no-repeat",
  WebkitMaskPosition: "center",
  maskImage: `url(${PLUGIN_ICON_WHITE})`,
  maskSize: "contain",
  maskRepeat: "no-repeat",
  maskPosition: "center",
};

type Status = {
  configured?: boolean;
  host?: string;
  port?: number;
  paused?: boolean;
  auto_upload?: boolean;
  queued?: number;
  pending?: number;
  uploading?: number;
  uploaded?: number;
  conflict?: number;
  host_missing?: number;
  deleted?: number;
  invalid?: number;
  excluded?: number;
  failed?: number;
  gone?: number;
  current_file?: string;
  watch_error?: string;
  scan_total?: number;
  scan_valid?: number;
  scan_skipped?: number;
  scan_error?: string;
  last_error?: string;
};

let gameBridge: { unregister?: () => void } | null = null;
let gameBridgeTimer: number | null = null;
let gameBridgeAttempts = 0;
let promptOpen = false;

function toast(title: string, body?: string) {
  try {
    toaster.toast({ title, body: body || "" });
  } catch {
    // ignore
  }
}

function appNameFor(appId: number): string {
  try {
    const store = (globalThis as any).appStore;
    return store?.GetAppOverviewByAppID?.(appId)?.display_name || "";
  } catch {
    return "";
  }
}

async function notifyGameExit(appId: number, name: string) {
  let result: any = null;
  try {
    result = await call<[number, string], any>("notify_game_exit", appId, name);
    toast("ShotMerge", `${name || appId} 已退出，优先上传截图`);
  } catch (error) {
    toast("ShotMerge", `加入上传队列失败：${String(error)}`);
    return;
  }

  const pending = Number(result?.pending || 0);
  const queued = Number(result?.queued || 0);
  if (pending <= 0 || queued <= 0 || promptOpen) return;

  try {
    if (typeof showModal !== "function" || !ConfirmModal) return;
    promptOpen = true;
    showModal(
      <ConfirmModal
        strTitle="ShotMerge"
        strDescription={`${name || appId} 的截图已优先上传。还有 ${pending} 张截图未上传，是否继续上传剩余截图？`}
        strOKButtonText="继续上传"
        strCancelButtonText="稍后"
        onOK={() => {
          promptOpen = false;
          void call("manual_upload");
        }}
        onCancel={() => {
          promptOpen = false;
        }}
      />,
    );
  } catch {
    promptOpen = false;
  }
}

function installGameBridge(): boolean {
  if (gameBridge) return true;
  const steam = (globalThis as any).SteamClient;
  const register = steam?.GameSessions?.RegisterForAppLifetimeNotifications;
  if (typeof register !== "function") return false;
  try {
    gameBridge = register.call(steam.GameSessions, (notification: any) => {
      if (!notification || notification.bRunning !== false) return;
      const appId = Number(notification.unAppID || 0);
      if (!Number.isFinite(appId) || appId <= 0) return;
      void notifyGameExit(appId, appNameFor(appId));
    });
    return true;
  } catch {
    gameBridge = null;
    return false;
  }
}

function ensureGameBridge() {
  if (installGameBridge()) return;
  if (gameBridgeTimer !== null) return;
  if (gameBridgeAttempts++ >= 20) return;
  gameBridgeTimer = window.setTimeout(() => {
    gameBridgeTimer = null;
    ensureGameBridge();
  }, 1500);
}

function stopGameBridge() {
  if (gameBridgeTimer !== null) {
    window.clearTimeout(gameBridgeTimer);
    gameBridgeTimer = null;
  }
  try {
    gameBridge?.unregister?.();
  } catch {
    // ignore
  }
  gameBridge = null;
}

const StatusRow = ({ label, value }: { label: string; value: string }) => (
  <PanelSectionRow>
    <div style={{
      display: "flex",
      alignItems: "flex-start",
      justifyContent: "space-between",
      gap: 14,
      width: "100%",
      minWidth: 0,
      padding: "7px 0",
    }}>
      <div style={{ color: "#8a93a3", flex: "0 0 auto", whiteSpace: "nowrap" }}>{label}</div>
      <div style={{
        color: "#eef2f8",
        flex: "1 1 auto",
        minWidth: 0,
        textAlign: "right",
        whiteSpace: "normal",
        overflowWrap: "anywhere",
        wordBreak: "break-word",
        lineHeight: 1.35,
      }}>{value}</div>
    </div>
  </PanelSectionRow>
);

const Content = () => {
  const [status, setStatus] = useState<Status | null>(null);
  const mounted = useRef(true);

  const refresh = async () => {
    try {
      const next = await call<[], Status>("get_status");
      if (mounted.current) setStatus(next || null);
    } catch (error) {
      if (mounted.current) setStatus((old) => ({ ...(old || {}), last_error: String(error) }));
    }
  };

  useEffect(() => {
    mounted.current = true;
    ensureGameBridge();
    void refresh();
    const listener = addEventListener<[Status]>("shotmerge_status", (next) => {
      if (mounted.current) setStatus(next);
    });
    return () => {
      mounted.current = false;
      removeEventListener("shotmerge_status", listener);
    };
  }, []);

  const pending = status?.pending ?? 0;
  const stateText = status?.paused
    ? "已暂停"
    : status?.current_file
      ? `正在上传：${status.current_file}`
      : pending > 0
        ? `${pending} 张待上传`
        : "空闲";

  return (
    <PanelSection title="ShotMerge 次要机">
      <StatusRow label="状态" value={stateText} />
      <StatusRow
        label="主机"
        value={status?.configured ? `${status.host}:${status.port}` : "未配置"}
      />
      <StatusRow
        label="待上传"
        value={`${pending} 张 · 已上传 ${status?.uploaded ?? 0} · 冲突 ${status?.conflict ?? 0}`}
      />
      <StatusRow label="主机缺失" value={`${status?.host_missing ?? 0} 张`} />
      <PanelSectionRow>
        <ButtonItem
          layout="below"
          onClick={() => {
            Navigation.Navigate(PANEL_PATH);
            Navigation.CloseSideMenus();
          }}
        >
          打开完整控制面板
        </ButtonItem>
        <ButtonItem
          layout="below"
          onClick={() => {
            Navigation.Navigate(ALBUM_PATH);
            Navigation.CloseSideMenus();
          }}
        >
          本机副本相册管理
        </ButtonItem>
      </PanelSectionRow>
    </PanelSection>
  );
};

export default definePlugin(() => {
  gameBridgeAttempts = 0;
  ensureGameBridge();
  try {
    routerHook.addRoute(PANEL_PATH, FullPanel);
  } catch {
    // 热重载时路由可能已存在。
  }
  try {
    routerHook.addRoute(ALBUM_PATH, AlbumPanel);
  } catch {
    // 热重载时路由可能已存在。
  }

  return {
    name: "ShotMerge",
    title: <div className={staticClasses.Title}>ShotMerge 次要机</div>,
    content: <Content />,
    icon: (
      <span
        aria-hidden="true"
        style={PLUGIN_ICON_STYLE}
      />
    ),
    onDismount() {
      stopGameBridge();
      try { routerHook.removeRoute(PANEL_PATH); } catch { /* ignore */ }
      try { routerHook.removeRoute(ALBUM_PATH); } catch { /* ignore */ }
    },
  };
});
