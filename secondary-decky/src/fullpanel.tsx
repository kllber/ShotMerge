import { useEffect, useRef, useState } from "react";
import { call, openFilePicker, FileSelectionType, addEventListener, removeEventListener, toaster } from "@decky/api";
import {
  DialogButton,
  Focusable,
  Navigation,
  ScrollPanel,
  ScrollPanelGroup,
  TextField,
  ToggleField,
} from "@decky/ui";
import { PANEL_ICON_COLOR } from "./icons";

export const PANEL_PATH = "/shotmerge-secondary";

type Config = {
  host: string;
  port: number;
  token: string;
  device_name: string;
  screenshot_root: string;
  auto_upload: boolean;
  paused: boolean;
  upload_concurrency: number;
  chunk_size: number;
  scan_on_start: boolean;
};

type Status = {
  configured?: boolean;
  host?: string;
  port?: number;
  device_name?: string;
  screenshot_root?: string;
  root_exists?: boolean;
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
  upload_concurrency?: number;
  chunk_size?: number;
};

const EMPTY_CONFIG: Config = {
  host: "",
  port: 8765,
  token: "",
  device_name: "",
  screenshot_root: "",
  auto_upload: true,
  paused: false,
  upload_concurrency: 1,
  chunk_size: 4 * 1024 * 1024,
  scan_on_start: true,
};

const C = {
  bg: "#101116",
  panel: "#181a20",
  panel2: "#1f222a",
  border: "rgba(255,255,255,0.10)",
  text: "#eef2f8",
  muted: "#99a3b6",
  accent: "#67a7ff",
  good: "#77d69b",
  warn: "#f0b86e",
  danger: "#ff8c8c",
};

const ScrollPanelGroupAny = ScrollPanelGroup as any;
const ScrollPanelAny = ScrollPanel as any;

const SECTIONS = [
  { id: "overview", label: "概览", icon: "◉" },
  { id: "connection", label: "连接主机", icon: "⌁" },
  { id: "screenshots", label: "截图目录", icon: "▣" },
  { id: "sync", label: "同步与校验", icon: "↻" },
  { id: "about", label: "关于", icon: "i" },
] as const;

type Section = (typeof SECTIONS)[number]["id"];

function toast(title: string, body?: string) {
  try {
    toaster.toast({ title, body: body || "" });
  } catch {
    // ignore
  }
}

function Row({ label, children, color }: { label: string; children: React.ReactNode; color?: string }) {
  return (
    <div style={{
      display: "flex",
      justifyContent: "space-between",
      alignItems: "center",
      gap: 20,
      padding: "14px 18px",
      borderBottom: `1px solid ${C.border}`,
    }}>
      <div style={{ color: C.muted, fontSize: 15 }}>{label}</div>
      <div style={{ color: color || C.text, fontSize: 15, textAlign: "right", wordBreak: "break-all" }}>{children}</div>
    </div>
  );
}

function Actions({ children }: { children: React.ReactNode }) {
  return (
    <div style={{
      display: "flex",
      gap: 10,
      flexWrap: "nowrap",
      alignItems: "center",
      marginBottom: 16,
      overflowX: "auto",
    }}>
      {children}
    </div>
  );
}

function Card({ children }: { children: React.ReactNode }) {
  return (
    <div style={{
      background: C.panel,
      border: `1px solid ${C.border}`,
      borderRadius: 14,
      overflow: "hidden",
    }}>
      {children}
    </div>
  );
}

export function FullPanel() {
  const [config, setConfig] = useState<Config>(EMPTY_CONFIG);
  const [status, setStatus] = useState<Status | null>(null);
  const [section, setSection] = useState<Section>("overview");
  const [busy, setBusy] = useState(false);
  const [focusedNav, setFocusedNav] = useState<string | null>(null);
  const mounted = useRef(true);
  const firstNavRef = useRef<HTMLDivElement | null>(null);

  useEffect(() => {
    const timer = window.setTimeout(() => firstNavRef.current?.focus(), 120);
    return () => window.clearTimeout(timer);
  }, []);

  const refresh = async () => {
    try {
      const [nextConfig, nextStatus] = await Promise.all([
        call<[], Config>("get_config"),
        call<[], Status>("get_status"),
      ]);
      if (!mounted.current) return;
      setConfig({ ...EMPTY_CONFIG, ...(nextConfig || {}) });
      setStatus(nextStatus || null);
    } catch (error) {
      if (mounted.current) setStatus((old) => ({ ...(old || {}), last_error: String(error) }));
    }
  };

  useEffect(() => {
    mounted.current = true;
    void refresh();
    const listener = addEventListener<[Status]>("shotmerge_status", (next) => {
      if (mounted.current) setStatus(next);
    });
    return () => {
      mounted.current = false;
      removeEventListener("shotmerge_status", listener);
    };
  }, []);

  const update = <K extends keyof Config>(key: K, value: Config[K]) =>
    setConfig((old) => ({ ...old, [key]: value }));

  const saveConfig = async (next: Config) => {
    setBusy(true);
    try {
      const result = await call<[any], any>("update_config", {
        ...next,
        port: Number(next.port) || 8765,
      });
      if (result?.ok) {
        toast("ShotMerge", "配置已保存");
        await refresh();
      } else {
        toast("ShotMerge", result?.message || "保存失败");
      }
    } catch (error) {
      toast("ShotMerge", `保存失败：${String(error)}`);
    } finally {
      setBusy(false);
    }
  };

  const pickFolder = async () => {
    try {
      const result = await openFilePicker(
        FileSelectionType.FOLDER,
        config.screenshot_root || "/home",
        false,
        true,
      );
      if (result?.path) {
        const next = { ...config, screenshot_root: result.path };
        setConfig(next);
        await saveConfig(next);
      }
    } catch (error) {
      if (!String(error).toLowerCase().includes("cancel"))
        toast("ShotMerge", `选择目录失败：${String(error)}`);
    }
  };

  const test = async () => {
    setBusy(true);
    try {
      const result = await call<[], any>("test_connection");
      toast("ShotMerge", result?.message || (result?.ok ? "连接成功" : "连接失败"));
    } catch (error) {
      toast("ShotMerge", `测试失败：${String(error)}`);
    } finally {
      setBusy(false);
    }
  };

  const verify = async () => {
    setBusy(true);
    try {
      const result = await call<[], any>("verify_uploaded");
      toast("ShotMerge", `校验完成：检查 ${result?.checked ?? 0}，主机缺失 ${result?.missing ?? 0}`);
      await refresh();
    } catch (error) {
      toast("ShotMerge", `校验失败：${String(error)}`);
    } finally {
      setBusy(false);
    }
  };

  const verifiedOnOpen = useRef(false);

  useEffect(() => {
    if (section !== "sync" || verifiedOnOpen.current) return;
    verifiedOnOpen.current = true;
    void verify();
  }, [section]);

  const requeueMissing = async () => {
    setBusy(true);
    try {
      const result = await call<[], any>("requeue_host_missing");
      toast("ShotMerge", `已重新加入队列：${result?.queued ?? 0}`);
      await refresh();
    } catch (error) {
      toast("ShotMerge", `重新上传失败：${String(error)}`);
    } finally {
      setBusy(false);
    }
  };

  const navigateBack = () => {
    try {
      Navigation.NavigateBack();
    } catch {
      try { Navigation.Navigate("/deck"); } catch { /* ignore */ }
    }
  };

  const pending = status?.pending ?? 0;
  const stateText = status?.paused
    ? "已暂停"
    : status?.current_file
      ? `正在上传 ${status.current_file}`
      : pending > 0 ? `${pending} 张待上传` : "空闲";

  return (
    <ScrollPanelGroupAny style={{ width: "100%", height: "100%", display: "flex" }}>
      <ScrollPanelAny style={{ flex: 1, minHeight: 0 }}>
        <Focusable
          flow-children="geometric"
          onCancel={navigateBack}
          style={{
            display: "flex",
            width: "100%",
            minHeight: "100vh",
            boxSizing: "border-box",
            background: C.bg,
            color: C.text,
            fontFamily: "Motiva Sans, Arial, sans-serif",
          }}>
          <aside style={{
            width: 280,
            flex: "0 0 280px",
            position: "sticky",
            top: 0,
            alignSelf: "flex-start",
            minHeight: "100vh",
            background: C.panel,
            borderRight: `1px solid ${C.border}`,
            padding: "60px 18px 60px",
            display: "flex",
            flexDirection: "column",
            boxSizing: "border-box",
          }}>
        <div style={{ display: "flex", alignItems: "center", gap: 12, padding: "0 10px" }}>
          <img
            src={PANEL_ICON_COLOR}
            alt=""
            draggable={false}
            style={{
              width: 44,
              height: 44,
              borderRadius: 12,
              objectFit: "cover",
              display: "block",
            }}
          />
          <div>
            <div style={{ fontSize: 20, fontWeight: 800 }}>ShotMerge</div>
            <div style={{ fontSize: 12, color: C.muted }}>次要机 · 控制面板</div>
          </div>
        </div>

        <div style={{ display: "flex", flexDirection: "column", gap: 6, marginTop: 26 }}>
          {SECTIONS.map((item) => (
            <DialogButton
              key={item.id}
              ref={item.id === "overview" ? firstNavRef : undefined}
              preferredFocus={item.id === "overview"}
              onGamepadFocus={() => setFocusedNav(item.id)}
              onGamepadBlur={() => setFocusedNav((old) => old === item.id ? null : old)}
              onClick={() => setSection(item.id)}
              style={{
                display: "flex",
                justifyContent: "flex-start",
                alignItems: "center",
                gap: 14,
                width: "100%",
                padding: "13px 16px",
                borderRadius: 10,
                background: section === item.id ? "rgba(103,167,255,0.18)" : "transparent",
                boxShadow: focusedNav === item.id ? `0 0 0 3px ${C.accent}` : undefined,
                borderLeft: section === item.id ? `3px solid ${C.accent}` : "3px solid transparent",
                color: section === item.id ? C.text : C.muted,
                fontSize: 16,
              }}
            >
              <span style={{ width: 20, textAlign: "center" }}>{item.icon}</span>
              <span>{item.label}</span>
            </DialogButton>
          ))}
        </div>

          </aside>

          <div style={{ flex: 1, minWidth: 0, padding: "60px 42px 60px", boxSizing: "border-box" }}>
            <div style={{ maxWidth: 980, margin: "0 auto", width: "100%" }}>
          <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center", marginBottom: 24 }}>
            <div>
              <div style={{ fontSize: 30, fontWeight: 800 }}>
                {SECTIONS.find((x) => x.id === section)?.label}
              </div>
              <div style={{ color: C.muted, marginTop: 6 }}>SteamOS / Decky 次要机设置</div>
            </div>
            <DialogButton onClick={navigateBack} style={{ padding: "10px 20px", width: "auto" }}>
              返回
            </DialogButton>
          </div>

          {section === "overview" ? (
            <div style={{ display: "flex", flexDirection: "column", gap: 18 }}>
              <Actions>
                <DialogButton disabled={busy} onClick={() => void call("manual_upload").then(refresh)} style={{ width: "auto", padding: "12px 20px" }}>
                  立即上传未传
                </DialogButton>
                <DialogButton disabled={busy} onClick={() => void call("rescan").then(refresh)} style={{ width: "auto", padding: "12px 20px" }}>
                  重新扫描
                </DialogButton>
                <DialogButton disabled={busy} onClick={verify} style={{ width: "auto", padding: "12px 20px" }}>
                  校验已上传
                </DialogButton>
              </Actions>
              <Card>
                <Row label="状态" color={status?.paused ? C.warn : status?.last_error ? C.danger : C.good}>{stateText}</Row>
                <Row label="主机">{status?.configured ? `${status.host}:${status.port}` : "未配置"}</Row>
                <Row label="待上传">{`${pending} 张`}</Row>
                <Row label="已上传">{`${status?.uploaded ?? 0} 张`}</Row>
                <Row label="主机缺失" color={(status?.host_missing ?? 0) > 0 ? C.warn : C.text}>{`${status?.host_missing ?? 0} 张`}</Row>
                <Row label="冲突">{`${status?.conflict ?? 0} 张`}</Row>
                <Row label="空/损坏">{`${status?.invalid ?? 0} 张`}</Row>
                <Row label="已排除">{`${status?.excluded ?? 0} 张`}</Row>
                <Row label="失败">{`${status?.failed ?? 0} 张`}</Row>
                <Row label="监听">{status?.watch_error || "正常"}</Row>
              </Card>
            </div>
          ) : null}

          {section === "connection" ? (
            <div style={{ display: "flex", flexDirection: "column", gap: 16 }}>
              <Actions>
                <DialogButton disabled={busy} onClick={() => void saveConfig(config)} style={{ width: "auto", padding: "12px 22px" }}>
                  保存连接配置
                </DialogButton>
                <DialogButton disabled={busy} onClick={test} style={{ width: "auto", padding: "12px 22px" }}>
                  测试主机连接
                </DialogButton>
              </Actions>
              <Card>
                <div style={{ padding: 18 }}>
                  <div style={{ display: "flex", flexDirection: "column", gap: 12 }}>
                    <TextField label="主机 IP / 地址" value={config.host} onChange={(e) => update("host", e.target.value)} />
                    <TextField label="端口" value={String(config.port)} onChange={(e) => update("port", Number(e.target.value) || 0)} />
                    <TextField label="访问令牌" value={config.token} onChange={(e) => update("token", e.target.value)} />
                    <TextField label="本机设备名" value={config.device_name} onChange={(e) => update("device_name", e.target.value)} />
                  </div>
                </div>
              </Card>
            </div>
          ) : null}

          {section === "screenshots" ? (
            <div style={{ display: "flex", flexDirection: "column", gap: 16 }}>
              <Actions>
                <DialogButton disabled={busy} onClick={pickFolder} style={{ width: "auto", padding: "10px 18px" }}>
                  选择截图目录…
                </DialogButton>
                <DialogButton disabled={busy} onClick={() => void saveConfig(config)} style={{ width: "auto", padding: "10px 18px" }}>
                  保存截图目录
                </DialogButton>
                <DialogButton disabled={busy} onClick={() => void call("rescan").then(refresh)} style={{ width: "auto", padding: "10px 18px" }}>
                  重扫描未传截图
                </DialogButton>
              </Actions>
              <Card>
                <div style={{ padding: 18, display: "flex", flexDirection: "column", gap: 12 }}>
                  <TextField label="Steam 外部副本根目录" value={config.screenshot_root} onChange={(e) => update("screenshot_root", e.target.value)} />
                  <ToggleField
                    label="自动上传新截图"
                    checked={!!config.auto_upload}
                    onChange={(value) => {
                      const next = { ...config, auto_upload: value };
                      setConfig(next);
                      void saveConfig(next);
                    }}
                  />
                  <ToggleField
                    label="暂停全部上传"
                    checked={!!config.paused}
                    onChange={(value) => {
                      setConfig((old) => ({ ...old, paused: value }));
                      void call("set_paused", value).then(refresh);
                    }}
                  />
                  <div style={{ color: C.muted, fontSize: 13 }}>
                    只监听这一层；不递归子文件夹，不移动/改名/删除源截图。
                  </div>
                </div>
              </Card>
              <Card>
                <Row label="目录存在">{status?.root_exists ? "是" : "否"}</Row>
                <Row label="扫描结果">{`${status?.scan_total ?? 0} 个文件 · 可识别 ${status?.scan_valid ?? 0} 张 · 跳过 ${status?.scan_skipped ?? 0}`}</Row>
                <Row label="命名规则">AppID_时间戳_序号.扩展名（不能是 .jpg.png 双扩展名）</Row>
              </Card>
            </div>
          ) : null}

          {section === "sync" ? (
            <div style={{ display: "flex", flexDirection: "column", gap: 16 }}>
              <Actions>
                <DialogButton disabled={busy} onClick={verify} style={{ width: "auto", padding: "12px 20px" }}>
                  校验已上传
                </DialogButton>
                <DialogButton disabled={busy} onClick={requeueMissing} style={{ width: "auto", padding: "12px 20px" }}>
                  重新上传主机缺失
                </DialogButton>
              </Actions>
              <Card>
                <Row label="主机缺失">{`${status?.host_missing ?? 0} 张`}</Row>
                <Row label="说明">主机上已不存在的已上传文件；不会自动重传或自动删除。</Row>
              </Card>
              <div style={{ color: C.muted, fontSize: 13, lineHeight: 1.7 }}>
                校验只会向主机查询已上传文件的哈希是否存在。主机缺失时标记为“主机缺失”，不会自动覆盖或删除。
                “重新上传”会把缺失文件重新入队；如需删除本机副本，请使用 QAM 的“本机副本相册管理”。
              </div>
            </div>
          ) : null}

          {section === "about" ? (
            <Card>
              <Row label="插件">ShotMerge 次要机</Row>
              <Row label="版本">0.1.0</Row>
              <Row label="作者">kllber</Row>
              <Row label="项目地址" color={C.accent}>https://github.com/kllber/ShotMerge</Row>
              <Row label="GitHub 发布页" color={C.accent}>https://github.com/kllber/ShotMerge/releases</Row>
              <Row label="职责">监听、优先上传、状态记录；不做目录整理</Row>
              <Row label="数据位置">Decky settings / runtime 目录</Row>
              <Row label="权限">不使用 root，不修改系统网络</Row>
              <Row label="上传并发">{`${status?.upload_concurrency ?? 1} 个 worker`}</Row>
              <Row label="分块大小">{`${Math.round((status?.chunk_size ?? 4194304) / 1024 / 1024)} MB`}</Row>
            </Card>
          ) : null}
            </div>
          </div>
        </Focusable>
      </ScrollPanelAny>
    </ScrollPanelGroupAny>
  );
}
