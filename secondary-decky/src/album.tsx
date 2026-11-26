import { useEffect, useMemo, useRef, useState } from "react";
import { call, toaster } from "@decky/api";
import {
  ConfirmModal,
  DialogButton,
  Focusable,
  Navigation,
  ScrollPanel,
  ScrollPanelGroup,
  showModal,
} from "@decky/ui";
import { PANEL_PATH } from "./fullpanel";

export const ALBUM_PATH = "/shotmerge-album";

const ScrollPanelGroupAny = ScrollPanelGroup as any;
const ScrollPanelAny = ScrollPanel as any;

type AlbumItem = {
  path: string;
  name: string;
  app_id: number;
  size: number;
  mtime: number;
  url: string;
};

type AlbumData = {
  ok?: boolean;
  need_config?: boolean;
  message?: string;
  root?: string;
  items?: AlbumItem[];
  total?: number;
  skipped?: number;
  count?: number;
};

const C = {
  bg: "#101116",
  panel: "#181a20",
  panel2: "#20242c",
  border: "rgba(255,255,255,0.12)",
  text: "#eef2f8",
  muted: "#99a3b6",
  accent: "#67a7ff",
  danger: "#ff8c8c",
  good: "#77d69b",
};

const SAFE_TOP = 60;
const SAFE_BOTTOM = 56;
const PAGE_SIZE = 120;

function toast(title: string, body?: string) {
  try {
    toaster.toast({ title, body: body || "" });
  } catch {
    // ignore
  }
}

function formatSize(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes <= 0) return "0 B";
  if (bytes >= 1024 * 1024) return `${(bytes / 1024 / 1024).toFixed(1)} MB`;
  if (bytes >= 1024) return `${Math.round(bytes / 1024)} KB`;
  return `${bytes} B`;
}

function formatTime(seconds: number): string {
  try {
    return new Date(seconds * 1000).toLocaleString();
  } catch {
    return "";
  }
}

function back() {
  try {
    Navigation.NavigateBack();
  } catch {
    try { Navigation.Navigate("/deck"); } catch { /* ignore */ }
  }
}

export function AlbumPanel() {
  const [data, setData] = useState<AlbumData | null>(null);
  const [loading, setLoading] = useState(true);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const [selected, setSelected] = useState<Set<string>>(new Set());
  const [visible, setVisible] = useState(PAGE_SIZE);
  const [multiSelect, setMultiSelect] = useState(false);
  const [viewerPath, setViewerPath] = useState<string | null>(null);
  const [focusedPath, setFocusedPath] = useState<string | null>(null);
  const alive = useRef(true);
  const closed = useRef(false);
  const didInitialFocus = useRef(false);
  const firstCardRef = useRef<HTMLDivElement | null>(null);
  const cardRefs = useRef<Map<string, HTMLDivElement>>(new Map());
  const sentinelRef = useRef<HTMLDivElement | null>(null);
  const closeViewerRef = useRef<HTMLDivElement | null>(null);

  const load = async () => {
    setLoading(true);
    setError("");
    try {
      const result = await call<[], AlbumData>("open_album");
      if (!alive.current) return;
      if (!result?.ok) {
        setData(result || null);
        setError(result?.message || "无法打开本机副本相册");
        return;
      }
      setData(result);
      setSelected(new Set());
      setVisible(PAGE_SIZE);
    } catch (exc) {
      if (alive.current) setError(`打开相册失败：${String(exc)}`);
    } finally {
      if (alive.current) setLoading(false);
    }
  };

  useEffect(() => {
    alive.current = true;
    void load();
    return () => {
      alive.current = false;
      // 页面关闭/路由离开后停止临时图片服务器，不留下后台线程。
      void call("close_album");
    };
  }, []);

  const close = () => {
    if (closed.current) return;
    closed.current = true;
    void call("close_album").finally(back);
  };

  const items = data?.items || [];
  const shown = useMemo(() => items.slice(0, visible), [items, visible]);
  const viewerIndex = viewerPath ? items.findIndex((item) => item.path === viewerPath) : -1;
  const viewerItem = viewerIndex >= 0 ? items[viewerIndex] : null;
  const viewerOpen = viewerItem !== null;

  useEffect(() => {
    if (didInitialFocus.current || loading || error || viewerPath) return;
    if (shown.length === 0) return;
    didInitialFocus.current = true;
    const timer = window.setTimeout(() => firstCardRef.current?.focus(), 120);
    return () => window.clearTimeout(timer);
  }, [loading, error, viewerPath, shown.length]);

  const closeViewer = () => {
    const path = viewerPath;
    setViewerPath(null);
    window.requestAnimationFrame(() => {
      if (path) cardRefs.current.get(path)?.focus();
    });
  };

  const toggle = (path: string) => {
    setSelected((old) => {
      const next = new Set(old);
      if (next.has(path)) next.delete(path);
      else next.add(path);
      return next;
    });
  };

  const stepViewer = (direction: number) => {
    if (items.length === 0 || viewerIndex < 0) return;
    const next = (viewerIndex + direction + items.length) % items.length;
    setViewerPath(items[next].path);
  };

  const doDelete = async (paths: string[]) => {
    if (busy || paths.length === 0) return;
    setBusy(true);
    try {
      const result = await call<[string[]], any>("delete_album_items", paths);
      const deleted = Number(result?.deleted || 0);
      const errors = Number(result?.errors || 0);
      toast("ShotMerge", `已删除 ${deleted} 张本机副本${errors ? `，失败 ${errors} 张` : ""}`);
      setViewerPath(null);
      await load();
    } catch (exc) {
      toast("ShotMerge", `删除失败：${String(exc)}`);
    } finally {
      if (alive.current) setBusy(false);
    }
  };

  const confirmDelete = (paths: string[]) => {
    if (paths.length === 0) return;
    const count = paths.length;
    try {
      showModal(
        <ConfirmModal
          strTitle="删除本机副本原照片"
          strDescription={`将从本机删除 ${count} 张副本截图。这里删除的是本机原照片，不是主机上的归档；删除后不可恢复，也不会再上传。确定继续？`}
          strOKButtonText={`确认删除 ${count} 张`}
          strCancelButtonText="取消"
          bDestructiveWarning
          onOK={() => void doDelete(paths)}
        />,
      );
    } catch {
      toast("ShotMerge", "当前 Decky 版本不支持确认框，无法执行删除");
    }
  };

  const selectedPaths = Array.from(selected);
  const canShowMore = items.length > shown.length;

  useEffect(() => {
    const node = sentinelRef.current;
    if (!node || !canShowMore) return;
    const observer = new IntersectionObserver(
      (entries) => {
        if (entries.some((entry) => entry.isIntersecting)) {
          setVisible((value) => Math.min(items.length, value + PAGE_SIZE));
        }
      },
      { root: null, rootMargin: "600px 0px", threshold: 0 },
    );
    observer.observe(node);
    return () => observer.disconnect();
  }, [canShowMore, items.length]);

  useEffect(() => {
    if (!viewerOpen) return;
    const timer = window.setTimeout(() => closeViewerRef.current?.focus(), 80);
    return () => window.clearTimeout(timer);
  }, [viewerOpen]);

  const sideButton = (label: string, onClick: () => void, disabled = false, color?: string) => (
    <DialogButton
      disabled={disabled}
      onClick={onClick}
      style={{
        width: "100%",
        padding: "11px 14px",
        color: color || C.text,
        textAlign: "left",
      }}
    >
      {label}
    </DialogButton>
  );

  const viewerOverlay = viewerItem ? (
    <div style={{ position: "fixed", inset: 0, zIndex: 100, background: C.bg }}>
      <Focusable
        flow-children="geometric"
        onCancel={closeViewer}
        style={{
          width: "100%",
          height: "100%",
          boxSizing: "border-box",
          paddingTop: SAFE_TOP,
          paddingBottom: SAFE_BOTTOM,
          background: C.bg,
          color: C.text,
          fontFamily: "Motiva Sans, Arial, sans-serif",
          display: "flex",
          flexDirection: "column",
          overflow: "hidden",
        }}
      >
        <div style={{
          display: "flex",
          alignItems: "center",
          justifyContent: "space-between",
          gap: 16,
          padding: "0 26px 12px",
        }}>
          <div style={{ minWidth: 0 }}>
            <div style={{ fontSize: 20, fontWeight: 800, overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap" }}>
              {viewerItem.name}
            </div>
            <div style={{ color: C.muted, fontSize: 12, marginTop: 4 }}>
              AppID {viewerItem.app_id} · {formatSize(viewerItem.size)} · {formatTime(viewerItem.mtime)}
            </div>
          </div>
          <DialogButton
            ref={closeViewerRef}
            preferredFocus
            onClick={closeViewer}
            aria-label="关闭"
            style={{ width: 44, height: 38, padding: 0, fontSize: 18 }}
          >
            ✕
          </DialogButton>
        </div>
        <div style={{
          flex: 1,
          minHeight: 0,
          display: "flex",
          alignItems: "center",
          justifyContent: "center",
          padding: "0 12px",
        }}>
          <img
            src={viewerItem.url}
            alt={viewerItem.name}
            draggable={false}
            style={{
              width: "100%",
              height: "100%",
              maxWidth: "100%",
              maxHeight: "100%",
              objectFit: "contain",
            }}
          />
        </div>
        <div style={{
          display: "flex",
          alignItems: "center",
          justifyContent: "center",
          gap: 14,
          paddingTop: 14,
        }}>
          <DialogButton onClick={() => stepViewer(-1)} style={{ width: "auto", padding: "10px 20px" }}>上一张</DialogButton>
          <DialogButton onClick={() => stepViewer(1)} style={{ width: "auto", padding: "10px 20px" }}>下一张</DialogButton>
        </div>
      </Focusable>
    </div>
  ) : null;

  return (
    <>
      <div style={{ visibility: viewerItem ? "hidden" : "visible", display: "flex", width: "100%", height: "100%" }}>
        <ScrollPanelGroupAny style={{ width: "100%", height: "100%", display: "flex" }}>
      <ScrollPanelAny style={{ flex: 1, minHeight: 0 }}>
        <Focusable
          onCancel={close}
          flow-children="geometric"
          style={{
            display: "flex",
            width: "100%",
            minHeight: "100vh",
            boxSizing: "border-box",
            background: C.bg,
            color: C.text,
            fontFamily: "Motiva Sans, Arial, sans-serif",
          }}
        >
          <aside style={{
            width: 252,
            flex: "0 0 252px",
            position: "sticky",
            top: 0,
            alignSelf: "flex-start",
            minHeight: "100vh",
            background: C.panel,
            borderRight: `1px solid ${C.border}`,
            padding: "60px 16px 56px",
            display: "flex",
            flexDirection: "column",
            boxSizing: "border-box",
          }}>
        <div style={{ fontSize: 26, fontWeight: 800, lineHeight: 1.15 }}>
          本机副本相册
        </div>
        <div style={{ color: C.muted, marginTop: 6, fontSize: 13 }}>
          只管理本机副本原照片
        </div>

        <div style={{
          marginTop: 16,
          padding: 12,
          borderRadius: 10,
          background: C.panel2,
          color: C.muted,
          fontSize: 12,
          lineHeight: 1.55,
          wordBreak: "break-all",
        }}>
          <div>{items.length} 张 · 新的在上</div>
          <div style={{ marginTop: 5 }}>{data?.root || "未设置目录"}</div>
        </div>

        <div style={{
          marginTop: 12,
          color: C.danger,
          fontSize: 12,
          lineHeight: 1.55,
        }}>
          删除的是本机副本原照片，不会删除 Steam 原生截图；删除不可恢复，也不会再上传。
        </div>

        <div style={{ display: "flex", flexDirection: "column", gap: 8, marginTop: 16 }}>
          {sideButton(
            multiSelect ? "退出多选" : "多选",
            () => {
              setMultiSelect((value) => {
                if (value) setSelected(new Set());
                return !value;
              });
            },
            busy,
            multiSelect ? C.accent : C.text,
          )}
          {multiSelect ? sideButton(
            `删除选中${selected.size ? ` (${selected.size})` : ""}`,
            () => confirmDelete(selectedPaths),
            !selected.size || busy,
            selected.size ? C.danger : C.muted,
          ) : null}
          {sideButton("刷新", () => void load(), busy)}
        </div>

        <div style={{ marginTop: "auto", paddingTop: 12, color: C.muted, fontSize: 11, lineHeight: 1.6 }}>
          {multiSelect ? "A 选择/取消卡片" : "A 打开大图"}<br />
          右摇杆滚动右侧页面
        </div>
          </aside>

          <div style={{ flex: 1, minWidth: 0, padding: "60px 22px 56px", boxSizing: "border-box" }}>
            {loading ? (
              <div style={{ color: C.muted, padding: 24 }}>正在读取本机副本…</div>
            ) : error ? (
              <div style={{
                maxWidth: 760,
                margin: "40px auto",
                background: C.panel,
                border: `1px solid ${C.border}`,
                borderRadius: 14,
                padding: 26,
              }}>
                <div style={{ fontSize: 22, fontWeight: 700 }}>无法打开本机副本相册</div>
                <div style={{ color: C.muted, marginTop: 10, lineHeight: 1.7 }}>{error}</div>
                <div style={{ display: "flex", gap: 10, marginTop: 20 }}>
                  {data?.need_config ? (
                    <DialogButton
                      onClick={() => {
                        void call("close_album");
                        Navigation.Navigate(PANEL_PATH);
                      }}
                      style={{ width: "auto", padding: "11px 18px" }}
                    >
                      打开完整控制面板设置
                    </DialogButton>
                  ) : null}
                  <DialogButton onClick={close} style={{ width: "auto", padding: "11px 18px" }}>
                    返回
                  </DialogButton>
                </div>
              </div>
            ) : items.length === 0 ? (
              <div style={{ color: C.muted, textAlign: "center", padding: 60 }}>
                当前本机副本目录没有可识别的截图。
              </div>
            ) : (
              <>
                <div style={{ color: C.muted, fontSize: 12, margin: "0 0 10px 2px" }}>
                  {items.length} 张 · 已显示 {shown.length} 张
                  {data?.skipped ? ` · 跳过 ${data.skipped} 个非截图文件` : ""}
                </div>
                <div style={{
                  display: "grid",
                  gridTemplateColumns: "repeat(auto-fill, minmax(150px, 1fr))",
                  gap: 12,
                }}>
                  {shown.map((item, index) => {
                    const isSelected = selected.has(item.path);
                    const isFocused = focusedPath === item.path;
                    return (
                      <DialogButton
                        key={item.path}
                        preferredFocus={index === 0}
                        ref={(element) => {
                          if (element) {
                            cardRefs.current.set(item.path, element);
                            if (index === 0) firstCardRef.current = element;
                          } else {
                            cardRefs.current.delete(item.path);
                          }
                        }}
                        onGamepadFocus={() => setFocusedPath(item.path)}
                        onGamepadBlur={() => setFocusedPath((old) => old === item.path ? null : old)}
                        onClick={() => {
                          if (multiSelect) toggle(item.path);
                          else setViewerPath(item.path);
                        }}
                        style={{
                          display: "flex",
                          flexDirection: "column",
                          alignItems: "stretch",
                          width: "100%",
                          padding: 0,
                          overflow: "hidden",
                          borderRadius: 11,
                          border: isSelected ? `2px solid ${C.accent}` : `1px solid ${C.border}`,
                          boxShadow: isFocused ? `0 0 0 3px ${C.accent}` : undefined,
                          background: isSelected ? "rgba(103,167,255,0.16)" : C.panel,
                          color: C.text,
                        }}
                      >
                        <div style={{
                          position: "relative",
                          height: 106,
                          background: C.panel2,
                          overflow: "hidden",
                        }}>
                          <img
                            src={item.url}
                            alt={item.name}
                            draggable={false}
                            loading="lazy"
                            style={{ width: "100%", height: "100%", objectFit: "cover" }}
                          />
                          {multiSelect ? (
                            <div style={{
                              position: "absolute",
                              left: 8,
                              top: 8,
                              width: 20,
                              height: 20,
                              borderRadius: 5,
                              border: `2px solid ${isSelected ? C.accent : "rgba(255,255,255,0.7)"}`,
                              background: isSelected ? C.accent : "rgba(0,0,0,0.45)",
                              display: "flex",
                              alignItems: "center",
                              justifyContent: "center",
                              color: "#08101e",
                              fontWeight: 900,
                            }}>{isSelected ? "✓" : ""}</div>
                          ) : null}
                        </div>
                        <div style={{ padding: "7px 9px", textAlign: "left", minWidth: 0 }}>
                          <div style={{
                            fontSize: 11,
                            fontWeight: 700,
                            overflow: "hidden",
                            textOverflow: "ellipsis",
                            whiteSpace: "nowrap",
                          }}>{item.name}</div>
                          <div style={{ color: C.muted, fontSize: 10, marginTop: 3 }}>
                            AppID {item.app_id} · {formatSize(item.size)}
                          </div>
                          <div style={{ color: C.muted, fontSize: 10, marginTop: 1 }}>
                            {formatTime(item.mtime)}
                          </div>
                        </div>
                      </DialogButton>
                    );
                  })}
                  {canShowMore ? (
                    <div ref={sentinelRef} style={{ height: 1 }} aria-hidden="true" />
                  ) : null}
                </div>
              </>
            )}
          </div>
        </Focusable>
      </ScrollPanelAny>
    </ScrollPanelGroupAny>
      </div>
      {viewerOverlay}
    </>
  );
}
