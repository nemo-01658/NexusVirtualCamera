import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  Activity,
  ArrowDown,
  ArrowUp,
  Camera,
  Check,
  Copy,
  Download,
  Eraser,
  Eye,
  EyeOff,
  Film,
  Globe,
  Layers,
  MonitorPlay,
  Pencil,
  Play,
  Plus,
  RefreshCw,
  Settings as SettingsIcon,
  Sliders,
  Square,
  Trash2,
  Upload,
  Video,
  Volume2,
  VolumeX,
  X,
} from 'lucide-react';
import {
  CameraDeviceModel,
  CameraFormatModel,
  CameraSceneModel,
  DiagnosticEntry,
  NexusConnectionState,
  OutputResolutionConfig,
  SceneSourceItem,
  UpdaterState,
} from './types/nexus';
import {
  createDefaultScene,
  loadActiveSceneId,
  loadAutoCheckUpdates,
  loadInstalledVersion,
  loadOutputConfig,
  loadScenes,
  saveActiveSceneId,
  saveAutoCheckUpdates,
  saveInstalledVersion,
  saveOutputConfig,
  saveScenes,
} from './services/sceneStore';
import {
  deleteVideoBlob,
  enumerateCameraDevices,
  loadVideoBlobUrl,
  openCameraStream,
  saveVideoBlob,
} from './services/mediaPipeline';
import {
  compareVersions,
  downloadWithProgressAndHash,
  fetchLatestRelease,
} from './services/updaterService';
import {
  DesktopBridgeStatus,
  DesktopBrowserBridgeClient,
} from './services/browserBridgeClient';
import { CanvasPreview } from './components/CanvasPreview';
import { SettingsModal } from './components/SettingsModal';

function makeFittedBox(
  naturalW: number,
  naturalH: number,
  canvasW: number,
  canvasH: number,
  scaleFactor = 1,
  offsetCorner: 'center' | 'bottom-right' = 'center'
): { x: number; y: number; width: number; height: number } {
  const aspect = naturalW / Math.max(1, naturalH);
  let w = canvasW * scaleFactor;
  let h = w / aspect;
  if (h > canvasH * scaleFactor) {
    h = canvasH * scaleFactor;
    w = h * aspect;
  }
  w = Math.max(64, Math.round(w));
  h = Math.max(64, Math.round(h));
  if (offsetCorner === 'bottom-right') {
    const pad = Math.round(Math.min(canvasW, canvasH) * 0.03);
    return {
      x: Math.max(0, canvasW - w - pad),
      y: Math.max(0, canvasH - h - pad),
      width: w,
      height: h,
    };
  }
  return {
    x: Math.round((canvasW - w) / 2),
    y: Math.round((canvasH - h) / 2),
    width: w,
    height: h,
  };
}

export function App() {
  const initialScenes = useMemo(() => loadScenes(), []);
  const [scenes, setScenes] = useState<CameraSceneModel[]>(initialScenes);
  const [activeSceneId, setActiveSceneId] = useState<string>(() => loadActiveSceneId(initialScenes));
  const [selectedSourceId, setSelectedSourceId] = useState<string | null>(
    () => initialScenes.find((s) => s.id === loadActiveSceneId(initialScenes))?.sources[0]?.id ?? null
  );
  const [outputConfig, setOutputConfig] = useState<OutputResolutionConfig>(() => loadOutputConfig());

  // Camera discovery & active streams
  const [cameras, setCameras] = useState<CameraDeviceModel[]>([]);
  const [selectedCameraId, setSelectedCameraId] = useState<string>('');
  const [cameraNeedsPermission, setCameraNeedsPermission] = useState(false);
  const [cameraFormats, setCameraFormats] = useState<CameraFormatModel[]>([]);
  const [cameraStreams, setCameraStreams] = useState<Record<string, MediaStream>>({});
  const cameraStreamsRef = useRef<Record<string, MediaStream>>({});
  cameraStreamsRef.current = cameraStreams;

  // Browser -> Desktop App Camera Bridge
  const [bridgeStatus, setBridgeStatus] = useState<DesktopBridgeStatus>({
    connected: false,
    streaming: false,
    port: null,
    framesSent: 0,
  });
  const bridgeClientRef = useRef<DesktopBrowserBridgeClient | null>(null);

  // Virtual Camera Output state
  const [connectionState, setConnectionState] = useState<NexusConnectionState>(NexusConnectionState.Idle);
  const [statusMessage, setStatusMessage] = useState<string>('Idle');
  const [isVirtualCamLive, setIsVirtualCamLive] = useState(false);
  const [virtualStream, setVirtualStream] = useState<MediaStream | null>(null);

  // Recording output check
  const [isRecording, setIsRecording] = useState(false);
  const recorderRef = useRef<MediaRecorder | null>(null);
  const recordedChunksRef = useRef<Blob[]>([]);

  // UI chrome state
  const [sourceAddTab, setSourceAddTab] = useState<'camera' | 'video'>('camera');
  const [diagnosticsOpen, setDiagnosticsOpen] = useState(false);
  const [diagnostics, setDiagnostics] = useState<DiagnosticEntry[]>([]);
  const [settingsOpen, setSettingsOpen] = useState(false);
  const [settingsTab, setSettingsTab] = useState<'video' | 'output' | 'updates'>('video');
  const [isFullscreen, setIsFullscreen] = useState(false);
  const [dockHeight, setDockHeight] = useState(290);

  // Scene editor state
  const [sceneEditorMode, setSceneEditorMode] = useState<'add' | 'rename' | null>(null);
  const [sceneNameDraft, setSceneNameDraft] = useState('');
  const [sceneEditorError, setSceneEditorError] = useState<string | null>(null);
  const [sceneDeleteConfirm, setSceneDeleteConfirm] = useState(false);

  // Auto-updater state
  const [updater, setUpdater] = useState<UpdaterState>(() => ({
    installedVersion: loadInstalledVersion(),
    autoCheck: loadAutoCheckUpdates(),
    status: 'idle',
    latestRelease: null,
    progressBytes: 0,
    totalBytes: 0,
    speedBps: 0,
    signatureStatus: 'none',
  }));
  const downloadAbortRef = useRef<AbortController | null>(null);
  const videoInputRef = useRef<HTMLInputElement>(null);

  const activeScene = useMemo(
    () => scenes.find((s) => s.id === activeSceneId) ?? scenes[0] ?? createDefaultScene(),
    [scenes, activeSceneId]
  );

  const selectedSource = useMemo(
    () => activeScene.sources.find((s) => s.id === selectedSourceId) ?? null,
    [activeScene, selectedSourceId]
  );

  const appendDiagnostic = useCallback((message: string, level: 'info' | 'warn' | 'error' = 'info') => {
    const now = new Date();
    const ts = now.toTimeString().slice(0, 8);
    setDiagnostics((prev) => [
      ...prev.slice(-249),
      { id: crypto.randomUUID(), timestamp: ts, level, message },
    ]);
  }, []);

  const setAppState = useCallback(
    (state: NexusConnectionState, message: string) => {
      setConnectionState(state);
      setStatusMessage(message);
      appendDiagnostic(message, state === NexusConnectionState.Faulted ? 'error' : 'info');
    },
    [appendDiagnostic]
  );

  // Persist scenes whenever committed
  useEffect(() => {
    saveScenes(scenes);
  }, [scenes]);

  useEffect(() => {
    if (activeSceneId) saveActiveSceneId(activeSceneId);
  }, [activeSceneId]);

  useEffect(() => {
    saveOutputConfig(outputConfig);
  }, [outputConfig]);

  // Restore saved video blobs from IndexedDB on initial mount
  useEffect(() => {
    let cancelled = false;
    (async () => {
      const updates: Array<{ sceneId: string; sourceId: string; url: string }> = [];
      for (const scene of initialScenes) {
        for (const src of scene.sources) {
          if (src.kind === 'video' && src.videoStorageKey && !src.videoObjectUrl) {
            const url = await loadVideoBlobUrl(src.videoStorageKey);
            if (url && !cancelled) {
              updates.push({ sceneId: scene.id, sourceId: src.id, url });
            }
          }
        }
      }
      if (!cancelled && updates.length > 0) {
        setScenes((prev) =>
          prev.map((sc) => ({
            ...sc,
            sources: sc.sources.map((src) => {
              const hit = updates.find((u) => u.sceneId === sc.id && u.sourceId === src.id);
              return hit ? { ...src, videoObjectUrl: hit.url, videoMissing: false } : src;
            }),
          }))
        );
        appendDiagnostic(`Restored ${updates.length} persisted video source(s) from local media store.`);
      }
    })();
    return () => {
      cancelled = true;
    };
  }, [initialScenes, appendDiagnostic]);

  // Ensure camera streams are opened for any camera source in the active scene
  const ensureCameraStream = useCallback(
    async (deviceId: string): Promise<MediaStream | null> => {
      if (!deviceId) return null;
      if (cameraStreamsRef.current[deviceId]) {
        return cameraStreamsRef.current[deviceId];
      }
      try {
        const { stream, formats } = await openCameraStream(
          deviceId,
          outputConfig.width,
          outputConfig.height,
          outputConfig.fps
        );
        setCameraStreams((prev) => ({ ...prev, [deviceId]: stream }));
        if (formats.length > 0) {
          setCameraFormats(formats);
        }
        return stream;
      } catch (err) {
        const msg = err instanceof Error ? err.message : String(err);
        appendDiagnostic(`Could not open camera stream (${deviceId}): ${msg}`, 'warn');
        return null;
      }
    },
    [outputConfig.width, outputConfig.height, outputConfig.fps, appendDiagnostic]
  );

  // Discover cameras
  const refreshCameras = useCallback(
    async (requestPermission = false) => {
      setAppState(NexusConnectionState.Discovering, 'Discovering camera devices...');
      try {
        const { devices, permissionDenied, needsPermission } =
          await enumerateCameraDevices(requestPermission);
        setCameras(devices);
        setCameraNeedsPermission(needsPermission);

        if (permissionDenied) {
          setAppState(
            NexusConnectionState.InputReady,
            'Camera permission was declined. You can still use video-file scenes or grant permission in browser settings.'
          );
          return;
        }

        if (devices.length === 0) {
          setSelectedCameraId('');
          setAppState(
            isVirtualCamLive ? NexusConnectionState.Running : NexusConnectionState.Idle,
            'No physical or virtual camera devices detected. Video-file scenes remain ready.'
          );
          return;
        }

        const nextId =
          devices.find((d) => d.id === selectedCameraId)?.id ?? devices[0].id;
        setSelectedCameraId(nextId);

        setAppState(
          isVirtualCamLive ? NexusConnectionState.Running : NexusConnectionState.InputReady,
          needsPermission
            ? `Detected ${devices.length} camera(s). Click Refresh / Allow to unlock OBS Virtual Camera & webcam names.`
            : `Found ${devices.length} camera device(s).`
        );
      } catch (err) {
        const msg = err instanceof Error ? err.message : String(err);
        setAppState(NexusConnectionState.Faulted, `Camera discovery error: ${msg}`);
      }
    },
    [selectedCameraId, isVirtualCamLive, setAppState]
  );

  useEffect(() => {
    refreshCameras(false);
    const handler = () => refreshCameras(false);
    navigator.mediaDevices?.addEventListener?.('devicechange', handler);
    return () => {
      navigator.mediaDevices?.removeEventListener?.('devicechange', handler);
    };
  }, [refreshCameras]);

  // Open streams for camera sources present in the active scene
  useEffect(() => {
    for (const src of activeScene.sources) {
      if (src.kind === 'camera' && src.cameraId && !cameraStreamsRef.current[src.cameraId]) {
        void ensureCameraStream(src.cameraId);
      }
    }
  }, [activeScene.sources, ensureCameraStream]);

  // Cleanup camera streams & bridge on unmount
  useEffect(() => {
    return () => {
      bridgeClientRef.current?.stop();
      Object.values(cameraStreamsRef.current).forEach((stream) => {
        stream.getTracks().forEach((t) => t.stop());
      });
    };
  }, []);

  // Auto-updater check
  const handleCheckUpdates = useCallback(async () => {
    setUpdater((prev) => ({
      ...prev,
      status: 'checking',
      errorMessage: undefined,
    }));
    appendDiagnostic('Checking GitHub releases for Nexus Virtual Camera updates...');
    try {
      const release = await fetchLatestRelease();
      const isNewer = compareVersions(release.version, updater.installedVersion) > 0;
      setUpdater((prev) => ({
        ...prev,
        status: isNewer ? 'available' : 'up-to-date',
        latestRelease: release,
        lastCheckedAt: new Date().toISOString(),
        expectedSha256: release.asset?.sha256,
        errorMessage: undefined,
      }));
      appendDiagnostic(
        isNewer
          ? `Update available: ${release.tagName} (installed v${updater.installedVersion}).`
          : `Application is up to date (v${updater.installedVersion}).`
      );
    } catch (err) {
      const msg = err instanceof Error ? err.message : String(err);
      setUpdater((prev) => ({
        ...prev,
        status: 'error',
        lastCheckedAt: new Date().toISOString(),
        errorMessage: msg,
      }));
      appendDiagnostic(`Update check failed: ${msg}`, 'warn');
    }
  }, [updater.installedVersion, appendDiagnostic]);

  useEffect(() => {
    if (updater.autoCheck) {
      const timer = window.setTimeout(() => {
        void handleCheckUpdates();
      }, 1200);
      return () => window.clearTimeout(timer);
    }
  }, []); // run once on startup if autoCheck enabled

  const handleDownloadUpdate = useCallback(async () => {
    const asset = updater.latestRelease?.asset;
    if (!asset) {
      setUpdater((prev) => ({
        ...prev,
        status: 'error',
        errorMessage: 'No MSI installer asset was found in this release.',
      }));
      return;
    }

    downloadAbortRef.current?.abort();
    const controller = new AbortController();
    downloadAbortRef.current = controller;

    setUpdater((prev) => ({
      ...prev,
      status: 'downloading',
      progressBytes: 0,
      totalBytes: asset.size,
      speedBps: 0,
      computedSha256: undefined,
      signatureStatus: 'none',
      errorMessage: undefined,
    }));
    appendDiagnostic(`Downloading ${asset.name} (${asset.downloadUrl})...`);

    try {
      const { blob, sha256 } = await downloadWithProgressAndHash(
        asset.downloadUrl,
        asset.size,
        (p) => {
          setUpdater((prev) => ({
            ...prev,
            progressBytes: p.receivedBytes,
            totalBytes: p.totalBytes,
            speedBps: p.speedBps,
          }));
        },
        controller.signal
      );

      setUpdater((prev) => ({ ...prev, status: 'verifying' }));
      const expected = asset.sha256?.toLowerCase();
      if (expected && sha256.toLowerCase() !== expected) {
        setUpdater((prev) => ({
          ...prev,
          status: 'error',
          computedSha256: sha256,
          expectedSha256: expected,
          signatureStatus: 'mismatch',
          errorMessage: 'Downloaded installer SHA-256 digest did not match the release manifest. Update aborted safely.',
        }));
        appendDiagnostic('SHA-256 verification FAILED! Installer discarded.', 'error');
        return;
      }

      const blobUrl = URL.createObjectURL(blob);
      setUpdater((prev) => ({
        ...prev,
        status: 'ready-to-install',
        computedSha256: sha256,
        expectedSha256: expected,
        signatureStatus: expected ? 'verified-sha256' : 'unverified-no-digest',
        downloadedBlobUrl: blobUrl,
        downloadedFileName: asset.name,
      }));
      appendDiagnostic(`Downloaded & hashed ${asset.name} (SHA-256: ${sha256}).`);
    } catch (err) {
      if (err instanceof DOMException && err.name === 'AbortError') {
        setUpdater((prev) => ({
          ...prev,
          status: 'available',
          progressBytes: 0,
          speedBps: 0,
          errorMessage: 'Download canceled safely.',
        }));
        appendDiagnostic('Update download canceled by user.');
        return;
      }
      const msg = err instanceof Error ? err.message : String(err);
      setUpdater((prev) => ({
        ...prev,
        status: 'error',
        errorMessage: `Download interrupted or blocked by browser CORS policy (${msg}). Use the direct MSI download link below or verify a downloaded MSI locally.`,
      }));
      appendDiagnostic(`Update download error: ${msg}`, 'warn');
    }
  }, [updater.latestRelease, appendDiagnostic]);

  const handleCancelDownload = useCallback(() => {
    downloadAbortRef.current?.abort();
  }, []);

  const handleInstallAndRestart = useCallback(() => {
    const nextVersion = updater.latestRelease?.version;
    if (!nextVersion) return;
    if (updater.signatureStatus === 'mismatch') {
      appendDiagnostic('Cannot install update with mismatched SHA-256.', 'error');
      return;
    }

    // Preserve all scenes, transforms, and output configuration before restart
    saveScenes(scenes);
    saveActiveSceneId(activeScene.id);
    saveOutputConfig(outputConfig);
    saveInstalledVersion(nextVersion);

    setUpdater((prev) => ({
      ...prev,
      installedVersion: nextVersion,
      status: 'installed',
    }));
    appendDiagnostic(`Applied update to v${nextVersion}. Scenes & settings preserved.`);
  }, [updater.latestRelease, updater.signatureStatus, scenes, activeScene.id, outputConfig, appendDiagnostic]);

  const handleVerifyLocalMsi = useCallback(
    (fileName: string, sha256: string, size: number) => {
      const expected = updater.latestRelease?.asset?.sha256?.toLowerCase();
      const matches = expected ? sha256.toLowerCase() === expected : undefined;
      setUpdater((prev) => ({
        ...prev,
        computedSha256: sha256,
        expectedSha256: expected,
        progressBytes: size,
        totalBytes: size,
        downloadedFileName: fileName,
        signatureStatus:
          matches === true
            ? 'verified-sha256'
            : matches === false
              ? 'mismatch'
              : 'unverified-no-digest',
        status: matches === false ? 'error' : updater.latestRelease ? 'ready-to-install' : prev.status,
        errorMessage:
          matches === false
            ? `Local file '${fileName}' SHA-256 does not match expected release digest.`
            : undefined,
      }));
      appendDiagnostic(`Verified local package '${fileName}' (${size} bytes) · SHA-256: ${sha256}`);
    },
    [updater.latestRelease, appendDiagnostic]
  );

  // Source CRUD & Layering on Active Scene
  const mutateActiveScene = useCallback(
    (updaterFn: (scene: CameraSceneModel) => CameraSceneModel) => {
      setScenes((prev) =>
        prev.map((sc) => (sc.id === activeScene.id ? updaterFn(sc) : sc))
      );
    },
    [activeScene.id]
  );

  const handleAddCameraSource = useCallback(
    async (device?: CameraDeviceModel) => {
      const targetDevice =
        device ||
        cameras.find((c) => c.id === selectedCameraId) ||
        cameras[0];

      if (!targetDevice) {
        // Request permission and try once
        await refreshCameras(true);
        return;
      }

      const stream = await ensureCameraStream(targetDevice.id);
      const trackSettings = stream?.getVideoTracks()[0]?.getSettings();
      const natW = trackSettings?.width || 1280;
      const natH = trackSettings?.height || 720;

      const hasExisting = activeScene.sources.length > 0;
      const box = makeFittedBox(
        natW,
        natH,
        outputConfig.width,
        outputConfig.height,
        hasExisting ? 0.34 : 1,
        hasExisting ? 'bottom-right' : 'center'
      );

      const newSource: SceneSourceItem = {
        id: crypto.randomUUID(),
        kind: 'camera',
        name: targetDevice.displayName,
        visible: true,
        ...box,
        naturalWidth: natW,
        naturalHeight: natH,
        cameraId: targetDevice.id,
        cameraDisplayName: targetDevice.displayName,
        audioVolume: 1,
        isMuted: true,
      };

      mutateActiveScene((sc) => ({
        ...sc,
        sources: [...sc.sources, newSource],
      }));
      setSelectedSourceId(newSource.id);
      appendDiagnostic(
        `Added camera source '${targetDevice.displayName}' to scene '${activeScene.name}'.`
      );
    },
    [
      cameras,
      selectedCameraId,
      refreshCameras,
      ensureCameraStream,
      activeScene.sources.length,
      activeScene.name,
      outputConfig.width,
      outputConfig.height,
      mutateActiveScene,
      appendDiagnostic,
    ]
  );

  const handleSwitchSelectedCamera = useCallback(
    async (device: CameraDeviceModel) => {
      setSelectedCameraId(device.id);
      if (!selectedSource || selectedSource.kind !== 'camera') return;
      await ensureCameraStream(device.id);
      mutateActiveScene((sc) => ({
        ...sc,
        sources: sc.sources.map((src) =>
          src.id === selectedSource.id
            ? {
                ...src,
                name: device.displayName,
                cameraId: device.id,
                cameraDisplayName: device.displayName,
              }
            : src
        ),
      }));
      appendDiagnostic(`Switched source '${selectedSource.name}' to camera '${device.displayName}'.`);
    },
    [selectedSource, ensureCameraStream, mutateActiveScene, appendDiagnostic]
  );

  const handleToggleDesktopBridge = useCallback(async () => {
    if (!bridgeClientRef.current) {
      bridgeClientRef.current = new DesktopBrowserBridgeClient((next) => {
        setBridgeStatus(next);
      });
    }

    if (bridgeStatus.streaming) {
      bridgeClientRef.current.stop();
      appendDiagnostic('Stopped Browser -> Desktop App camera bridge.');
      return;
    }

    const target =
      cameras.find((c) => c.id === selectedCameraId) ?? cameras[0];
    if (!target) {
      await refreshCameras(true);
      return;
    }

    const stream = await ensureCameraStream(target.id);
    if (!stream) {
      setBridgeStatus((prev) => ({
        ...prev,
        error: `Could not open '${target.displayName}'.`,
      }));
      return;
    }

    try {
      await bridgeClientRef.current.startStreaming(
        stream,
        target.id,
        target.displayName,
        outputConfig.width,
        outputConfig.height,
        outputConfig.fps
      );
      appendDiagnostic(
        `Streaming '${target.displayName}' from browser into Nexus Desktop App.`
      );
    } catch (err) {
      const msg = err instanceof Error ? err.message : String(err);
      setBridgeStatus((prev) => ({
        ...prev,
        connected: false,
        streaming: false,
        error: msg,
      }));
      appendDiagnostic(`Desktop bridge error: ${msg}`, 'warn');
    }
  }, [
    bridgeStatus.streaming,
    cameras,
    selectedCameraId,
    refreshCameras,
    ensureCameraStream,
    outputConfig.width,
    outputConfig.height,
    outputConfig.fps,
    appendDiagnostic,
  ]);

  const handleAddVideoFiles = useCallback(
    async (file: File) => {
      const objectUrl = URL.createObjectURL(file);
      const storageKey = `vid-${crypto.randomUUID()}`;
      const persisted = await saveVideoBlob(storageKey, file);

      const hasExisting = activeScene.sources.length > 0;
      const box = makeFittedBox(
        1920,
        1080,
        outputConfig.width,
        outputConfig.height,
        hasExisting ? 0.55 : 1,
        'center'
      );

      const newSource: SceneSourceItem = {
        id: crypto.randomUUID(),
        kind: 'video',
        name: file.name,
        visible: true,
        ...box,
        videoFileName: file.name,
        videoFileSize: file.size,
        videoStorageKey: persisted ? storageKey : undefined,
        videoObjectUrl: objectUrl,
        videoMissing: false,
        audioVolume: 1,
        isMuted: false,
      };

      mutateActiveScene((sc) => ({
        ...sc,
        sources: [...sc.sources, newSource],
      }));
      setSelectedSourceId(newSource.id);
      appendDiagnostic(
        `Added video source '${file.name}' to scene '${activeScene.name}'${
          persisted ? ' (persisted locally)' : ''
        }.`
      );
    },
    [activeScene.sources.length, activeScene.name, outputConfig.width, outputConfig.height, mutateActiveScene, appendDiagnostic]
  );

  const handleReplaceVideoFile = useCallback(
    async (sourceId: string, file: File) => {
      const existing = activeScene.sources.find((s) => s.id === sourceId);
      if (existing?.videoObjectUrl) URL.revokeObjectURL(existing.videoObjectUrl);
      if (existing?.videoStorageKey) await deleteVideoBlob(existing.videoStorageKey);

      const objectUrl = URL.createObjectURL(file);
      const storageKey = `vid-${crypto.randomUUID()}`;
      const persisted = await saveVideoBlob(storageKey, file);

      mutateActiveScene((sc) => ({
        ...sc,
        sources: sc.sources.map((src) =>
          src.id === sourceId
            ? {
                ...src,
                name: file.name,
                videoFileName: file.name,
                videoFileSize: file.size,
                videoStorageKey: persisted ? storageKey : undefined,
                videoObjectUrl: objectUrl,
                videoMissing: false,
              }
            : src
        ),
      }));
      appendDiagnostic(`Replaced video source with '${file.name}'.`);
    },
    [activeScene.sources, mutateActiveScene, appendDiagnostic]
  );

  const handleUpdateSource = useCallback(
    (sourceId: string, patch: Partial<SceneSourceItem>, _persist = false) => {
      mutateActiveScene((sc) => ({
        ...sc,
        sources: sc.sources.map((src) => (src.id === sourceId ? { ...src, ...patch } : src)),
      }));
    },
    [mutateActiveScene]
  );

  const handleCommitSourceChange = useCallback(() => {
    saveScenes(scenes);
  }, [scenes]);

  const handleVideoDimensions = useCallback(
    (sourceId: string, natW: number, natH: number) => {
      mutateActiveScene((sc) => ({
        ...sc,
        sources: sc.sources.map((src) => {
          if (src.id !== sourceId) return src;
          if (src.naturalWidth === natW && src.naturalHeight === natH) return src;
          return { ...src, naturalWidth: natW, naturalHeight: natH };
        }),
      }));
    },
    [mutateActiveScene]
  );

  const handleDeleteSource = useCallback(
    async (sourceId: string) => {
      const target = activeScene.sources.find((s) => s.id === sourceId);
      if (!target) return;
      if (target.videoObjectUrl) URL.revokeObjectURL(target.videoObjectUrl);
      if (target.videoStorageKey) await deleteVideoBlob(target.videoStorageKey);

      mutateActiveScene((sc) => ({
        ...sc,
        sources: sc.sources.filter((s) => s.id !== sourceId),
      }));
      if (selectedSourceId === sourceId) {
        const remaining = activeScene.sources.filter((s) => s.id !== sourceId);
        setSelectedSourceId(remaining[remaining.length - 1]?.id ?? null);
      }
      appendDiagnostic(`Deleted ${target.kind} source '${target.name}' from scene '${activeScene.name}'.`);
    },
    [activeScene.sources, activeScene.name, selectedSourceId, mutateActiveScene, appendDiagnostic]
  );

  const handleMoveSourceOrder = useCallback(
    (sourceId: string, direction: 'up' | 'down' | 'front' | 'back') => {
      mutateActiveScene((sc) => {
        const idx = sc.sources.findIndex((s) => s.id === sourceId);
        if (idx === -1) return sc;
        const copy = [...sc.sources];
        const [item] = copy.splice(idx, 1);
        let nextIdx = idx;
        if (direction === 'up') nextIdx = Math.min(copy.length, idx + 1);
        if (direction === 'down') nextIdx = Math.max(0, idx - 1);
        if (direction === 'front') nextIdx = copy.length;
        if (direction === 'back') nextIdx = 0;
        copy.splice(nextIdx, 0, item);
        return { ...sc, sources: copy };
      });
    },
    [mutateActiveScene]
  );

  // Virtual Camera Start / Stop (Supports Camera scenes, Video-file scenes, and Multi-source scenes!)
  const handleStartVirtualCamera = useCallback(() => {
    setAppState(NexusConnectionState.Starting, 'Starting Nexus Virtual Camera media pipeline...');
    setIsVirtualCamLive(true);
    setAppState(
      NexusConnectionState.Running,
      `Nexus Virtual Camera is live (${outputConfig.width} × ${outputConfig.height} @ ${outputConfig.fps} FPS).`
    );
  }, [outputConfig.width, outputConfig.height, outputConfig.fps, setAppState]);

  const handleStopVirtualCamera = useCallback(() => {
    if (recorderRef.current && recorderRef.current.state !== 'inactive') {
      recorderRef.current.stop();
    }
    setIsVirtualCamLive(false);
    setVirtualStream(null);
    setAppState(NexusConnectionState.Idle, 'Nexus Virtual Camera stopped.');
  }, [setAppState]);

  const handleToggleRecording = useCallback(() => {
    if (isRecording) {
      recorderRef.current?.stop();
      return;
    }
    if (!virtualStream) return;
    try {
      const mimeType = MediaRecorder.isTypeSupported('video/webm;codecs=vp9')
        ? 'video/webm;codecs=vp9'
        : 'video/webm';
      const recorder = new MediaRecorder(virtualStream, { mimeType });
      recordedChunksRef.current = [];
      recorder.ondataavailable = (ev) => {
        if (ev.data.size > 0) recordedChunksRef.current.push(ev.data);
      };
      recorder.onstop = () => {
        setIsRecording(false);
        const blob = new Blob(recordedChunksRef.current, { type: mimeType });
        const url = URL.createObjectURL(blob);
        const a = document.createElement('a');
        a.href = url;
        a.download = `nexus-virtual-cam-${Date.now()}.webm`;
        a.click();
        setTimeout(() => URL.revokeObjectURL(url), 5000);
        appendDiagnostic('Saved recorded Virtual Camera output (.webm).');
      };
      recorder.start(500);
      recorderRef.current = recorder;
      setIsRecording(true);
      appendDiagnostic('Started recording Virtual Camera output stream.');
    } catch (err) {
      appendDiagnostic(`Recording failed: ${String(err)}`, 'error');
    }
  }, [isRecording, virtualStream, appendDiagnostic]);

  // Output resolution change handler — scales existing source boxes proportionally to keep visual framing
  const handleChangeOutputConfig = useCallback(
    (next: OutputResolutionConfig) => {
      const prevW = outputConfig.width;
      const prevH = outputConfig.height;
      if (next.width !== prevW || next.height !== prevH) {
        const sx = next.width / prevW;
        const sy = next.height / prevH;
        setScenes((prev) =>
          prev.map((sc) => ({
            ...sc,
            sources: sc.sources.map((src) => ({
              ...src,
              x: Math.round(src.x * sx),
              y: Math.round(src.y * sy),
              width: Math.max(48, Math.round(src.width * sx)),
              height: Math.max(48, Math.round(src.height * sy)),
            })),
          }))
        );
        appendDiagnostic(
          `Changed canvas & virtual camera output resolution to ${next.width} × ${next.height} @ ${next.fps} FPS.`
        );
      }
      setOutputConfig(next);
    },
    [outputConfig.width, outputConfig.height, appendDiagnostic]
  );

  // Scene CRUD
  const openAddScene = () => {
    let idx = scenes.length + 1;
    while (scenes.some((s) => s.name.toLowerCase() === `scene ${idx}`)) idx++;
    setSceneEditorMode('add');
    setSceneNameDraft(`Scene ${idx}`);
    setSceneEditorError(null);
    setSceneDeleteConfirm(false);
  };

  const openRenameScene = () => {
    setSceneEditorMode('rename');
    setSceneNameDraft(activeScene.name);
    setSceneEditorError(null);
    setSceneDeleteConfirm(false);
  };

  const commitSceneEditor = () => {
    const trimmed = sceneNameDraft.trim();
    if (!trimmed) {
      setSceneEditorError('Enter a scene name.');
      return;
    }
    const duplicate = scenes.some(
      (s) =>
        s.name.toLowerCase() === trimmed.toLowerCase() &&
        (sceneEditorMode === 'add' || s.id !== activeScene.id)
    );
    if (duplicate) {
      setSceneEditorError(`A scene named '${trimmed}' already exists.`);
      return;
    }
    if (sceneEditorMode === 'add') {
      const created = createDefaultScene(trimmed);
      setScenes((prev) => [...prev, created]);
      setActiveSceneId(created.id);
      setSelectedSourceId(null);
      appendDiagnostic(`Created scene '${trimmed}'.`);
    } else if (sceneEditorMode === 'rename') {
      setScenes((prev) =>
        prev.map((s) => (s.id === activeScene.id ? { ...s, name: trimmed } : s))
      );
      appendDiagnostic(`Renamed scene '${activeScene.name}' to '${trimmed}'.`);
    }
    setSceneEditorMode(null);
    setSceneEditorError(null);
  };

  const confirmDeleteScene = () => {
    if (scenes.length <= 1) return;
    const idx = scenes.findIndex((s) => s.id === activeScene.id);
    const remaining = scenes.filter((s) => s.id !== activeScene.id);
    const nextScene = remaining[Math.max(0, Math.min(idx, remaining.length - 1))];
    setScenes(remaining);
    setActiveSceneId(nextScene.id);
    setSelectedSourceId(nextScene.sources[0]?.id ?? null);
    setSceneDeleteConfirm(false);
    appendDiagnostic(`Deleted scene '${activeScene.name}'.`);
  };

  // Global keyboard shortcuts
  useEffect(() => {
    const onKeyDown = (e: KeyboardEvent) => {
      const target = e.target as HTMLElement | null;
      const isInput =
        target?.tagName === 'INPUT' ||
        target?.tagName === 'TEXTAREA' ||
        target?.tagName === 'SELECT';

      if (e.ctrlKey && e.key === ',') {
        e.preventDefault();
        setSettingsTab('video');
        setSettingsOpen(true);
        return;
      }
      if (e.key === 'F11') {
        e.preventDefault();
        setIsFullscreen((v) => !v);
        return;
      }
      if (e.key === 'Escape') {
        if (settingsOpen) setSettingsOpen(false);
        else if (isFullscreen) setIsFullscreen(false);
        else if (sceneEditorMode) setSceneEditorMode(null);
        else if (sceneDeleteConfirm) setSceneDeleteConfirm(false);
        return;
      }
      if (isInput || settingsOpen) return;

      if (selectedSource) {
        const step = e.shiftKey ? 10 : 2;
        if (e.key === 'ArrowLeft') {
          e.preventDefault();
          handleUpdateSource(selectedSource.id, { x: selectedSource.x - step }, true);
        } else if (e.key === 'ArrowRight') {
          e.preventDefault();
          handleUpdateSource(selectedSource.id, { x: selectedSource.x + step }, true);
        } else if (e.key === 'ArrowUp') {
          e.preventDefault();
          handleUpdateSource(selectedSource.id, { y: selectedSource.y - step }, true);
        } else if (e.key === 'ArrowDown') {
          e.preventDefault();
          handleUpdateSource(selectedSource.id, { y: selectedSource.y + step }, true);
        } else if (e.key === 'Delete') {
          e.preventDefault();
          void handleDeleteSource(selectedSource.id);
        }
      }
    };
    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  }, [
    settingsOpen,
    isFullscreen,
    sceneEditorMode,
    sceneDeleteConfirm,
    selectedSource,
    handleUpdateSource,
    handleDeleteSource,
  ]);

  // Splitter drag for resizing preview vs docks
  const startSplitterDrag = (e: React.PointerEvent) => {
    e.preventDefault();
    const startY = e.clientY;
    const startH = dockHeight;
    const onMove = (ev: PointerEvent) => {
      const nextH = Math.max(200, Math.min(500, startH - (ev.clientY - startY)));
      setDockHeight(nextH);
    };
    const onUp = () => {
      window.removeEventListener('pointermove', onMove);
      window.removeEventListener('pointerup', onUp);
    };
    window.addEventListener('pointermove', onMove);
    window.addEventListener('pointerup', onUp);
  };

  const hasNewerUpdate =
    updater.latestRelease !== null &&
    compareVersions(updater.latestRelease.version, updater.installedVersion) > 0;

  const activeCameraObj =
    cameras.find((c) => c.id === selectedCameraId) ??
    (selectedSource?.kind === 'camera' && selectedSource.cameraId
      ? cameras.find((c) => c.id === selectedSource.cameraId) ?? null
      : null);

  const effectiveSceneDb = activeScene.audioVolume > 0 ? (20 * Math.log10(activeScene.audioVolume)).toFixed(1) : '-∞';

  // Display sources top-to-bottom in layer order (highest z-index first like OBS)
  const layeredSourcesDesc = useMemo(
    () => [...activeScene.sources].map((s, idx) => ({ source: s, index: idx })).reverse(),
    [activeScene.sources]
  );

  return (
    <div className="h-screen w-screen flex flex-col bg-[#0E1014] text-[#E9ECF2] overflow-hidden">
      {/* Top Navigation Bar */}
      {!isFullscreen && (
        <header className="h-12 shrink-0 bg-[#1A1E25] border-b border-[#2A2F39] px-3.5 flex items-center justify-between">
          <div className="flex items-center gap-6">
            {/* Brand */}
            <div className="flex items-center gap-2.5">
              <div
                className="w-7 h-7 rounded-[7px] flex items-center justify-center shadow"
                style={{ background: 'linear-gradient(135deg, #5A90FF, #7A4DFF)' }}
              >
                <Video className="w-3.5 h-3.5 text-white" />
              </div>
              <div className="leading-tight">
                <div className="text-[10px] font-bold tracking-wider text-[#5A90FF]">NEXUS</div>
                <div className="text-[13.5px] font-semibold -mt-0.5">Virtual Camera</div>
              </div>
            </div>

            {/* Nav Buttons */}
            <nav className="flex items-center gap-1">
              <button
                type="button"
                onClick={() => {
                  setSettingsTab('video');
                  setSettingsOpen(true);
                }}
                title="Open settings (Ctrl+,)"
                className="h-8 px-3 rounded-[5px] flex items-center gap-1.5 text-[12px] font-semibold text-[#9AA2B3] hover:bg-[#272C36] hover:text-[#E9ECF2] transition-colors cursor-pointer"
              >
                <SettingsIcon className="w-3.5 h-3.5" />
                <span>Settings</span>
              </button>

              <button
                type="button"
                onClick={() => setDiagnosticsOpen((v) => !v)}
                title="Show or hide the diagnostics log"
                className={`h-8 px-3 rounded-[5px] flex items-center gap-1.5 text-[12px] font-semibold transition-colors cursor-pointer ${
                  diagnosticsOpen
                    ? 'bg-[#3D7BFD]/15 text-[#E9ECF2]'
                    : 'text-[#9AA2B3] hover:bg-[#272C36] hover:text-[#E9ECF2]'
                }`}
              >
                <Activity className="w-3.5 h-3.5" />
                <span>Diagnostics</span>
              </button>
            </nav>
          </div>

          <div className="flex items-center gap-2.5">
            {hasNewerUpdate && updater.latestRelease && (
              <button
                type="button"
                onClick={() => {
                  setSettingsTab('updates');
                  setSettingsOpen(true);
                }}
                className="h-7 px-2.5 rounded-full bg-[#3D7BFD]/20 border border-[#3D7BFD]/50 text-[#5A90FF] hover:bg-[#3D7BFD]/30 text-[11px] font-semibold flex items-center gap-1.5 cursor-pointer"
              >
                <Download className="w-3 h-3" />
                <span>Update {updater.latestRelease.tagName} available</span>
              </button>
            )}

            {/* Output Status Pill */}
            <div className="flex items-center gap-2 bg-[#1E222A] border border-[#3A404D] rounded-[13px] px-2.5 py-1">
              <span
                className={`w-2 h-2 rounded-full ${
                  isVirtualCamLive
                    ? 'bg-[#F04B5C]'
                    : connectionState === NexusConnectionState.Starting
                      ? 'bg-[#F2B52E]'
                      : 'bg-[#687082]'
                }`}
              />
              <span
                className={`text-[11px] font-bold tracking-wide ${
                  isVirtualCamLive ? 'text-[#E9ECF2]' : 'text-[#9AA2B3]'
                }`}
              >
                {isVirtualCamLive
                  ? 'VIRTUAL CAM LIVE'
                  : connectionState === NexusConnectionState.Starting
                    ? 'STARTING'
                    : 'VIRTUAL CAM OFF'}
              </span>
            </div>

            <button
              type="button"
              onClick={() => {
                setSettingsTab('updates');
                setSettingsOpen(true);
              }}
              title="Check for updates & manage releases"
              className="w-8 h-8 rounded-[5px] flex items-center justify-center text-[#9AA2B3] hover:bg-[#272C36] hover:text-[#E9ECF2] cursor-pointer"
            >
              <Download className="w-4 h-4" />
            </button>
          </div>
        </header>
      )}

      {/* Main Studio Area */}
      <div className={`flex-1 min-h-0 flex flex-col ${isFullscreen ? 'p-0' : 'px-2 pt-2'}`}>
        {/* Top Live Canvas Preview */}
        <div className="flex-1 min-h-[140px]">
          <CanvasPreview
            scene={activeScene}
            outputConfig={outputConfig}
            cameraStreams={cameraStreams}
            selectedSourceId={selectedSourceId}
            connectionState={connectionState}
            isVirtualCamLive={isVirtualCamLive}
            isFullscreen={isFullscreen}
            onSelectSource={setSelectedSourceId}
            onUpdateSource={handleUpdateSource}
            onCommitSourceChange={handleCommitSourceChange}
            onMoveSourceOrder={handleMoveSourceOrder}
            onDeleteSource={handleDeleteSource}
            onToggleFullscreen={() => setIsFullscreen((v) => !v)}
            onVideoDimensions={handleVideoDimensions}
            onVirtualStreamReady={setVirtualStream}
            onDiagnostic={appendDiagnostic}
          />
        </div>

        {/* Splitter & Bottom 4 Docks */}
        {!isFullscreen && (
          <>
            <div
              onPointerDown={startSplitterDrag}
              title="Drag to resize panels"
              className="h-2 shrink-0 cursor-row-resize flex items-center justify-center group"
            >
              <div className="w-12 h-0.5 rounded bg-transparent group-hover:bg-[#3A404D] transition-colors" />
            </div>

            <div
              className="shrink-0 grid grid-cols-1 md:grid-cols-12 gap-2 min-h-[210px]"
              style={{ height: `${dockHeight}px` }}
            >
              {/* 1. Scenes Dock */}
              <section className="md:col-span-3 bg-[#15181E] border border-[#2A2F39] rounded-lg flex flex-col min-h-0 overflow-hidden">
                <div className="h-9 shrink-0 bg-[#1A1E25] border-b border-[#2A2F39] px-3 flex items-center justify-between">
                  <div className="flex items-center gap-2">
                    <Layers className="w-3.5 h-3.5 text-[#9AA2B3]" />
                    <span className="text-[12px] font-semibold">Scenes</span>
                  </div>
                  <span className="text-[11px] text-[#687082]">{scenes.length}</span>
                </div>

                <div className="flex-1 overflow-y-auto p-1.5 space-y-0.5">
                  {scenes.map((scene) => {
                    const isSelected = scene.id === activeScene.id;
                    const hasVideo = scene.sources.some((s) => s.kind === 'video');
                    return (
                      <button
                        key={scene.id}
                        type="button"
                        onClick={() => {
                          setActiveSceneId(scene.id);
                          setSelectedSourceId(scene.sources[scene.sources.length - 1]?.id ?? null);
                          setSceneEditorMode(null);
                          setSceneDeleteConfirm(false);
                          appendDiagnostic(`Switched to scene '${scene.name}'.`);
                        }}
                        onDoubleClick={openRenameScene}
                        className={`relative w-full h-8 px-2.5 rounded-[5px] flex items-center justify-between gap-2 text-left text-[12.5px] transition-colors cursor-pointer ${
                          isSelected
                            ? 'bg-[#3D7BFD]/15 border border-[#3D7BFD]/40 text-[#E9ECF2]'
                            : 'border border-transparent text-[#E9ECF2] hover:bg-[#272C36]'
                        }`}
                      >
                        {isSelected && (
                          <span className="absolute left-0 top-1.5 bottom-1.5 w-[3px] rounded-r bg-[#3D7BFD]" />
                        )}
                        <div className="flex items-center gap-2 min-w-0">
                          {hasVideo ? (
                            <Film className="w-3.5 h-3.5 text-[#9AA2B3] shrink-0" />
                          ) : (
                            <Camera className="w-3.5 h-3.5 text-[#9AA2B3] shrink-0" />
                          )}
                          <span className="truncate">{scene.name}</span>
                        </div>
                        <span className="text-[10.5px] text-[#687082] shrink-0">
                          {scene.sources.length}
                        </span>
                      </button>
                    );
                  })}
                </div>

                {/* Inline Add / Rename Scene Editor */}
                {sceneEditorMode && (
                  <div className="p-2 border-t border-[#2A2F39] bg-[#1A1E25] space-y-1.5">
                    <div
                      className={`text-[11px] font-semibold ${
                        sceneEditorError ? 'text-[#F04B5C]' : 'text-[#9AA2B3]'
                      }`}
                    >
                      {sceneEditorError ||
                        (sceneEditorMode === 'add' ? 'New scene name' : 'Rename scene')}
                    </div>
                    <div className="flex items-center gap-1">
                      <input
                        autoFocus
                        value={sceneNameDraft}
                        onChange={(e) => setSceneNameDraft(e.target.value)}
                        onKeyDown={(e) => {
                          if (e.key === 'Enter') commitSceneEditor();
                          if (e.key === 'Escape') setSceneEditorMode(null);
                        }}
                        maxLength={80}
                        className="flex-1 min-w-0 h-7 px-2 rounded-[5px] bg-[#101318] border border-[#3A404D] text-[12px] text-[#E9ECF2] focus:outline-none focus:border-[#3D7BFD]"
                      />
                      <button
                        type="button"
                        onClick={commitSceneEditor}
                        title="Confirm (Enter)"
                        className="w-7 h-7 rounded-[5px] flex items-center justify-center text-[#34C77B] hover:bg-[#272C36] cursor-pointer"
                      >
                        <Check className="w-3.5 h-3.5" />
                      </button>
                      <button
                        type="button"
                        onClick={() => setSceneEditorMode(null)}
                        title="Cancel (Esc)"
                        className="w-7 h-7 rounded-[5px] flex items-center justify-center text-[#9AA2B3] hover:bg-[#272C36] cursor-pointer"
                      >
                        <X className="w-3.5 h-3.5" />
                      </button>
                    </div>
                  </div>
                )}

                {/* Inline Delete Scene Confirmation */}
                {sceneDeleteConfirm && (
                  <div className="p-2.5 border-t border-[#2A2F39] bg-[#26F04B5C]/30 space-y-2">
                    <div className="text-[12px] text-[#E9ECF2]">
                      Delete scene &lsquo;{activeScene.name}&rsquo;?
                    </div>
                    <div className="flex justify-end gap-1.5">
                      <button
                        type="button"
                        onClick={() => setSceneDeleteConfirm(false)}
                        className="h-7 px-2.5 rounded-[5px] bg-[#1E222A] border border-[#3A404D] text-[11.5px] font-semibold cursor-pointer"
                      >
                        Cancel
                      </button>
                      <button
                        type="button"
                        onClick={confirmDeleteScene}
                        className="h-7 px-2.5 rounded-[5px] bg-[#F04B5C]/25 border border-[#F04B5C] text-[#FFD0D5] text-[11.5px] font-semibold cursor-pointer"
                      >
                        Delete
                      </button>
                    </div>
                  </div>
                )}

                <div className="h-9 shrink-0 border-t border-[#2A2F39] px-1.5 flex items-center gap-0.5">
                  <button
                    type="button"
                    onClick={openAddScene}
                    title="Add scene"
                    className="w-7 h-7 rounded-[5px] flex items-center justify-center text-[#9AA2B3] hover:bg-[#272C36] hover:text-[#E9ECF2] cursor-pointer"
                  >
                    <Plus className="w-3.5 h-3.5" />
                  </button>
                  <button
                    type="button"
                    onClick={openRenameScene}
                    title="Rename scene (F2)"
                    className="w-7 h-7 rounded-[5px] flex items-center justify-center text-[#9AA2B3] hover:bg-[#272C36] hover:text-[#E9ECF2] cursor-pointer"
                  >
                    <Pencil className="w-3.5 h-3.5" />
                  </button>
                  <button
                    type="button"
                    disabled={scenes.length <= 1}
                    onClick={() => setSceneDeleteConfirm(true)}
                    title="Delete scene"
                    className="w-7 h-7 rounded-[5px] flex items-center justify-center text-[#9AA2B3] hover:bg-[#272C36] hover:text-[#F04B5C] disabled:opacity-35 cursor-pointer"
                  >
                    <Trash2 className="w-3.5 h-3.5" />
                  </button>
                </div>
              </section>

              {/* 2. Sources & Layering Dock */}
              <section className="md:col-span-4 bg-[#15181E] border border-[#2A2F39] rounded-lg flex flex-col min-h-0 overflow-hidden">
                <div className="h-9 shrink-0 bg-[#1A1E25] border-b border-[#2A2F39] px-3 flex items-center justify-between gap-2">
                  <div className="flex items-center gap-2 min-w-0">
                    <Sliders className="w-3.5 h-3.5 text-[#9AA2B3] shrink-0" />
                    <span className="text-[12px] font-semibold">Sources</span>
                    <span className="text-[11px] text-[#687082] truncate">· {activeScene.name}</span>
                  </div>

                  {/* Segmented Camera / Video Switcher */}
                  <div className="bg-[#101318] border border-[#2A2F39] rounded-[6px] p-0.5 flex items-center shrink-0">
                    <button
                      type="button"
                      onClick={() => setSourceAddTab('camera')}
                      className={`px-2 py-0.5 rounded-[4px] text-[11.5px] font-semibold flex items-center gap-1.5 cursor-pointer ${
                        sourceAddTab === 'camera'
                          ? 'bg-[#3D7BFD] text-white'
                          : 'text-[#9AA2B3] hover:text-[#E9ECF2]'
                      }`}
                    >
                      <Camera className="w-3 h-3" />
                      <span>Camera</span>
                    </button>
                    <button
                      type="button"
                      onClick={() => setSourceAddTab('video')}
                      className={`px-2 py-0.5 rounded-[4px] text-[11.5px] font-semibold flex items-center gap-1.5 cursor-pointer ${
                        sourceAddTab === 'video'
                          ? 'bg-[#3D7BFD] text-white'
                          : 'text-[#9AA2B3] hover:text-[#E9ECF2]'
                      }`}
                    >
                      <Film className="w-3 h-3" />
                      <span>Video file</span>
                    </button>
                  </div>
                </div>

                <div className="flex-1 min-h-0 grid grid-cols-1 lg:grid-cols-2 divide-y lg:divide-y-0 lg:divide-x divide-[#2A2F39]">
                  {/* Left: Active Scene Layers (Z-order) */}
                  <div className="flex flex-col min-h-0 p-2">
                    <div className="flex items-center justify-between mb-1.5 px-0.5">
                      <span className="text-[10.5px] font-semibold text-[#9AA2B3] tracking-wide">
                        SCENE LAYERS ({activeScene.sources.length})
                      </span>
                      <span className="text-[10px] text-[#687082]">Top renders above</span>
                    </div>

                    <div className="flex-1 overflow-y-auto space-y-1 bg-[#101318] border border-[#2A2F39] rounded-[6px] p-1">
                      {layeredSourcesDesc.length === 0 ? (
                        <div className="h-full min-h-[90px] flex items-center justify-center text-center px-3 text-[11.5px] text-[#687082]">
                          No sources yet. Add a camera or video source.
                        </div>
                      ) : (
                        layeredSourcesDesc.map(({ source, index }) => {
                          const isSel = source.id === selectedSourceId;
                          const isTop = index === activeScene.sources.length - 1;
                          const isBottom = index === 0;
                          return (
                            <div
                              key={source.id}
                              onClick={() => setSelectedSourceId(source.id)}
                              className={`group flex items-center justify-between gap-1 px-2 py-1.5 rounded-[5px] cursor-pointer text-[12px] ${
                                isSel
                                  ? 'bg-[#3D7BFD]/15 border border-[#3D7BFD]/40 text-[#E9ECF2]'
                                  : 'border border-transparent hover:bg-[#272C36]'
                              }`}
                            >
                              <div className="flex items-center gap-1.5 min-w-0">
                                {source.kind === 'camera' ? (
                                  <Camera className="w-3.5 h-3.5 text-[#5A90FF] shrink-0" />
                                ) : (
                                  <Film className="w-3.5 h-3.5 text-[#9B7BFF] shrink-0" />
                                )}
                                <span className={`truncate ${!source.visible ? 'opacity-45 line-through' : ''}`}>
                                  {source.name}
                                </span>
                              </div>

                              <div className="flex items-center gap-0.5 shrink-0">
                                <button
                                  type="button"
                                  disabled={isTop}
                                  onClick={(e) => {
                                    e.stopPropagation();
                                    handleMoveSourceOrder(source.id, 'up');
                                  }}
                                  title="Move layer up (above)"
                                  className="w-5 h-5 rounded flex items-center justify-center text-[#9AA2B3] hover:bg-[#1E222A] hover:text-[#E9ECF2] disabled:opacity-25 cursor-pointer"
                                >
                                  <ArrowUp className="w-3 h-3" />
                                </button>
                                <button
                                  type="button"
                                  disabled={isBottom}
                                  onClick={(e) => {
                                    e.stopPropagation();
                                    handleMoveSourceOrder(source.id, 'down');
                                  }}
                                  title="Move layer down (below)"
                                  className="w-5 h-5 rounded flex items-center justify-center text-[#9AA2B3] hover:bg-[#1E222A] hover:text-[#E9ECF2] disabled:opacity-25 cursor-pointer"
                                >
                                  <ArrowDown className="w-3 h-3" />
                                </button>
                                <button
                                  type="button"
                                  onClick={(e) => {
                                    e.stopPropagation();
                                    handleUpdateSource(source.id, { visible: !source.visible }, true);
                                  }}
                                  title={source.visible ? 'Hide layer' : 'Show layer'}
                                  className="w-5 h-5 rounded flex items-center justify-center text-[#9AA2B3] hover:bg-[#1E222A] hover:text-[#E9ECF2] cursor-pointer"
                                >
                                  {source.visible ? (
                                    <Eye className="w-3 h-3" />
                                  ) : (
                                    <EyeOff className="w-3 h-3 text-[#687082]" />
                                  )}
                                </button>
                                <button
                                  type="button"
                                  onClick={(e) => {
                                    e.stopPropagation();
                                    void handleDeleteSource(source.id);
                                  }}
                                  title="Delete source"
                                  className="w-5 h-5 rounded flex items-center justify-center text-[#9AA2B3] hover:bg-[#F04B5C]/20 hover:text-[#F04B5C] cursor-pointer"
                                >
                                  <Trash2 className="w-3 h-3" />
                                </button>
                              </div>
                            </div>
                          );
                        })
                      )}
                    </div>
                  </div>

                  {/* Right: Add / Manage Camera or Video Source */}
                  <div className="flex flex-col min-h-0 p-2">
                    {sourceAddTab === 'camera' ? (
                      <div className="flex flex-col h-full min-h-0">
                        <div className="flex items-center justify-between mb-1.5">
                          <span className="text-[10.5px] font-semibold text-[#9AA2B3] tracking-wide">
                            CAMERA DEVICES
                          </span>
                          <button
                            type="button"
                            onClick={() => void refreshCameras(true)}
                            title="Grant camera permission & refresh connected cameras"
                            className="px-2 py-0.5 rounded text-[11px] font-semibold text-[#9AA2B3] hover:bg-[#272C36] hover:text-[#E9ECF2] flex items-center gap-1 cursor-pointer"
                          >
                            <RefreshCw className="w-3 h-3" />
                            <span>Refresh</span>
                          </button>
                        </div>

                        <div className="flex-1 overflow-y-auto bg-[#101318] border border-[#2A2F39] rounded-[6px] p-1 space-y-0.5 mb-2">
                          {cameraNeedsPermission && (
                            <button
                              type="button"
                              onClick={() => void refreshCameras(true)}
                              className="w-full mb-1 px-2 py-1.5 rounded-[5px] bg-[#3D7BFD]/15 border border-[#3D7BFD]/45 text-[#5A90FF] hover:bg-[#3D7BFD]/25 text-[11px] font-semibold text-left cursor-pointer"
                            >
                              Allow browser camera access to reveal OBS Virtual Camera &amp; webcams
                            </button>
                          )}
                          {cameras.length === 0 ? (
                            <div className="h-full min-h-[68px] flex flex-col items-center justify-center text-center px-2">
                              <span className="text-[11.5px] font-semibold text-[#9AA2B3]">
                                No cameras found
                              </span>
                              <button
                                type="button"
                                onClick={() => void refreshCameras(true)}
                                className="mt-1 text-[11px] text-[#5A90FF] hover:underline cursor-pointer"
                              >
                                Request browser camera access
                              </button>
                            </div>
                          ) : (
                            cameras.map((cam) => {
                              const isSel = cam.id === selectedCameraId;
                              const isVirtual =
                                cam.displayName.toLowerCase().includes('virtual') ||
                                cam.displayName.toLowerCase().includes('obs');
                              return (
                                <button
                                  key={cam.id}
                                  type="button"
                                  onClick={() => setSelectedCameraId(cam.id)}
                                  className={`w-full px-2 py-1.5 rounded-[5px] flex items-center justify-between gap-2 text-left text-[12px] cursor-pointer ${
                                    isSel
                                      ? 'bg-[#3D7BFD]/15 border border-[#3D7BFD]/40 text-[#E9ECF2]'
                                      : 'border border-transparent text-[#E9ECF2] hover:bg-[#272C36]'
                                  }`}
                                >
                                  <div className="flex items-center gap-2 min-w-0">
                                    <Camera className="w-3.5 h-3.5 text-[#9AA2B3] shrink-0" />
                                    <span className="truncate">{cam.displayName}</span>
                                  </div>
                                  {isVirtual && (
                                    <span className="text-[9.5px] font-bold px-1.5 py-0.5 rounded bg-[#3D7BFD]/20 text-[#5A90FF] shrink-0">
                                      VIRTUAL
                                    </span>
                                  )}
                                </button>
                              );
                            })
                          )}
                        </div>

                        <div className="space-y-1.5">
                          <div className="flex items-center gap-1.5">
                            <button
                              type="button"
                              onClick={() => void handleAddCameraSource()}
                              className="flex-1 h-7 px-2.5 rounded-[5px] bg-[#1E222A] hover:bg-[#272C36] border border-[#3A404D] text-[11.5px] font-semibold flex items-center justify-center gap-1.5 cursor-pointer"
                            >
                              <Plus className="w-3.5 h-3.5" />
                              <span>Add camera</span>
                            </button>
                            {selectedSource?.kind === 'camera' && activeCameraObj && (
                              <button
                                type="button"
                                onClick={() => void handleSwitchSelectedCamera(activeCameraObj)}
                                title="Switch selected camera layer to this device"
                                className="h-7 px-2.5 rounded-[5px] bg-[#3D7BFD]/20 hover:bg-[#3D7BFD]/30 border border-[#3D7BFD]/50 text-[#E9ECF2] text-[11.5px] font-semibold cursor-pointer"
                              >
                                Switch
                              </button>
                            )}
                            <button
                              type="button"
                              onClick={() => void handleToggleDesktopBridge()}
                              title="Stream selected browser camera (including OBS Virtual Camera) to the Windows Desktop App"
                              className={`h-7 px-2.5 rounded-[5px] border text-[11px] font-semibold flex items-center gap-1.5 cursor-pointer ${
                                bridgeStatus.streaming
                                  ? 'bg-[#34C77B]/20 border-[#34C77B] text-[#34C77B]'
                                  : 'bg-[#1E222A] hover:bg-[#272C36] border-[#3A404D] text-[#5A90FF]'
                              }`}
                            >
                              <Globe className="w-3 h-3" />
                              <span>{bridgeStatus.streaming ? 'Bridge Live' : 'Send to App'}</span>
                            </button>
                          </div>
                          {bridgeStatus.error && (
                            <div className="text-[10.5px] text-[#F2B52E] leading-tight">
                              {bridgeStatus.error}
                            </div>
                          )}
                        </div>
                      </div>
                    ) : (
                      <div className="flex flex-col h-full min-h-0 justify-between gap-2">
                        <input
                          ref={videoInputRef}
                          type="file"
                          accept="video/mp4,video/webm,video/quicktime,video/x-matroska,video/x-msvideo,video/*"
                          className="hidden"
                          onChange={(e) => {
                            const file = e.target.files?.[0];
                            e.target.value = '';
                            if (!file) return;
                            if (
                              selectedSource?.kind === 'video' &&
                              selectedSource.videoMissing
                            ) {
                              void handleReplaceVideoFile(selectedSource.id, file);
                            } else {
                              void handleAddVideoFiles(file);
                            }
                          }}
                        />

                        <button
                          type="button"
                          onClick={() => videoInputRef.current?.click()}
                          className="flex-1 min-h-[82px] rounded-[6px] bg-[#101318] border border-dashed border-[#3A404D] hover:border-[#5A90FF] flex flex-col items-center justify-center px-3 py-2 text-center transition-colors cursor-pointer"
                        >
                          <div className="w-8 h-8 rounded-full bg-[#3D7BFD]/15 flex items-center justify-center mb-1.5">
                            <Upload className="w-4 h-4 text-[#5A90FF]" />
                          </div>
                          <div className="text-[12px] font-semibold text-[#E9ECF2]">
                            Add Video Source
                          </div>
                          <div className="text-[10.5px] text-[#687082]">
                            MP4, MKV, AVI, MOV, WMV or WEBM
                          </div>
                        </button>

                        {selectedSource?.kind === 'video' && (
                          <div className="bg-[#1E222A] border border-[#2A2F39] rounded-[6px] px-2.5 py-2 flex items-center justify-between gap-2">
                            <div className="min-w-0">
                              <div className="text-[11.5px] font-semibold text-[#E9ECF2] truncate">
                                {selectedSource.videoFileName || selectedSource.name}
                              </div>
                              <div className="text-[10.5px] text-[#9AA2B3]">
                                {selectedSource.videoMissing
                                  ? 'Re-select video file to resume playback'
                                  : 'Looping in canvas & virtual camera'}
                              </div>
                            </div>
                            <button
                              type="button"
                              onClick={() => void handleDeleteSource(selectedSource.id)}
                              className="h-6 px-2 rounded bg-[#26F04B5C]/40 border border-[#F04B5C]/60 text-[11px] text-[#FFD0D5] cursor-pointer shrink-0"
                            >
                              Remove
                            </button>
                          </div>
                        )}
                      </div>
                    )}
                  </div>
                </div>
              </section>

              {/* 3. Audio Mixer Dock */}
              <section className="md:col-span-2 bg-[#15181E] border border-[#2A2F39] rounded-lg flex flex-col min-h-0 overflow-hidden">
                <div className="h-9 shrink-0 bg-[#1A1E25] border-b border-[#2A2F39] px-3 flex items-center gap-2">
                  <Volume2 className="w-3.5 h-3.5 text-[#9AA2B3]" />
                  <span className="text-[12px] font-semibold">Audio Mixer</span>
                </div>

                <div className="flex-1 overflow-y-auto p-2.5 space-y-2.5">
                  <div className="bg-[#1E222A] border border-[#2A2F39] rounded-[6px] p-3 space-y-2.5">
                    <div className="flex items-center justify-between">
                      <span className="font-semibold text-[12px]">Scene audio</span>
                      <span className="font-mono text-[11.5px] text-[#9AA2B3]">
                        {Math.round(activeScene.audioVolume * 100)}%
                      </span>
                    </div>

                    <div className="flex items-center gap-2.5">
                      <input
                        type="range"
                        min={0}
                        max={1}
                        step={0.05}
                        value={activeScene.audioVolume}
                        onChange={(e) => {
                          const vol = Number(e.target.value);
                          mutateActiveScene((sc) => ({ ...sc, audioVolume: vol }));
                        }}
                        className="nexus-slider flex-1"
                        style={{
                          background: `linear-gradient(to right, #3D7BFD ${
                            activeScene.audioVolume * 100
                          }%, #3A404D ${activeScene.audioVolume * 100}%)`,
                          height: '4px',
                          borderRadius: '2px',
                        }}
                        aria-label="Scene audio volume"
                      />
                      <button
                        type="button"
                        onClick={() =>
                          mutateActiveScene((sc) => ({ ...sc, isMuted: !sc.isMuted }))
                        }
                        title={activeScene.isMuted ? 'Unmute scene audio' : 'Mute scene audio'}
                        className={`w-8 h-8 rounded-[5px] border flex items-center justify-center shrink-0 cursor-pointer ${
                          activeScene.isMuted
                            ? 'bg-[#F04B5C]/15 border-[#F04B5C] text-[#F04B5C]'
                            : 'bg-[#1E222A] border-[#3A404D] text-[#E9ECF2] hover:bg-[#272C36]'
                        }`}
                      >
                        {activeScene.isMuted ? (
                          <VolumeX className="w-4 h-4" />
                        ) : (
                          <Volume2 className="w-4 h-4" />
                        )}
                      </button>
                    </div>

                    <div className="flex items-center gap-2 text-[11.5px] text-[#9AA2B3]">
                      <span
                        className={`w-2 h-2 rounded-full ${
                          activeScene.isMuted
                            ? 'bg-[#F04B5C]'
                            : activeScene.audioVolume <= 0
                              ? 'bg-[#F2B52E]'
                              : 'bg-[#34C77B]'
                        }`}
                      />
                      <span>
                        {activeScene.isMuted
                          ? 'Muted'
                          : activeScene.audioVolume <= 0
                            ? 'Volume at 0%'
                            : `Audio on · ${effectiveSceneDb} dB`}
                      </span>
                    </div>
                  </div>

                  <p className="text-[11px] text-[#687082] px-0.5">
                    Volume and mute are saved per scene and control video-file playback audio.
                  </p>
                </div>
              </section>

              {/* 4. Controls Dock */}
              <section className="md:col-span-3 bg-[#15181E] border border-[#2A2F39] rounded-lg flex flex-col min-h-0 overflow-hidden">
                <div className="h-9 shrink-0 bg-[#1A1E25] border-b border-[#2A2F39] px-3 flex items-center gap-2">
                  <MonitorPlay className="w-3.5 h-3.5 text-[#9AA2B3]" />
                  <span className="text-[12px] font-semibold">Controls</span>
                </div>

                <div className="flex-1 overflow-y-auto p-2.5 space-y-1.5">
                  <button
                    type="button"
                    disabled={isVirtualCamLive}
                    onClick={handleStartVirtualCamera}
                    className="w-full h-9 rounded-[5px] bg-[#3D7BFD] hover:bg-[#5A90FF] disabled:opacity-40 text-white text-[12.5px] font-semibold flex items-center justify-center gap-2 cursor-pointer"
                  >
                    <Play className="w-3.5 h-3.5 fill-current" />
                    <span>Start Virtual Camera</span>
                  </button>

                  <button
                    type="button"
                    disabled={!isVirtualCamLive}
                    onClick={handleStopVirtualCamera}
                    className="w-full h-9 rounded-[5px] bg-[#F04B5C]/15 hover:bg-[#F04B5C]/25 border border-[#F04B5C] disabled:opacity-40 text-[#FFD0D5] text-[12.5px] font-semibold flex items-center justify-center gap-2 cursor-pointer"
                  >
                    <Square className="w-3.5 h-3.5 fill-current" />
                    <span>Stop Virtual Camera</span>
                  </button>

                  <div className="grid grid-cols-2 gap-1.5">
                    <button
                      type="button"
                      disabled={!isVirtualCamLive || !virtualStream}
                      onClick={handleToggleRecording}
                      className={`h-8 rounded-[5px] border text-[12px] font-semibold flex items-center justify-center gap-1.5 disabled:opacity-40 cursor-pointer ${
                        isRecording
                          ? 'bg-[#F04B5C]/25 border-[#F04B5C] text-[#FFD0D5]'
                          : 'bg-[#1E222A] hover:bg-[#272C36] border-[#3A404D] text-[#E9ECF2]'
                      }`}
                    >
                      <span
                        className={`w-2 h-2 rounded-full ${
                          isRecording ? 'bg-[#F04B5C] animate-pulse' : 'bg-[#9AA2B3]'
                        }`}
                      />
                      <span>{isRecording ? 'Stop Rec' : 'Record'}</span>
                    </button>

                    <button
                      type="button"
                      onClick={() => {
                        setSettingsTab(isVirtualCamLive ? 'output' : 'video');
                        setSettingsOpen(true);
                      }}
                      className="h-8 rounded-[5px] bg-[#1E222A] hover:bg-[#272C36] border border-[#3A404D] text-[#E9ECF2] text-[12px] font-semibold flex items-center justify-center gap-1.5 cursor-pointer"
                    >
                      <SettingsIcon className="w-3.5 h-3.5" />
                      <span>Settings</span>
                    </button>
                  </div>

                  <div className="bg-[#1E222A] border border-[#2A2F39] rounded-[6px] p-2.5 mt-1">
                    <div className="text-[10.5px] font-semibold text-[#9AA2B3] tracking-wide mb-0.5">
                      OUTPUT DEVICE
                    </div>
                    <div className="text-[11.5px] text-[#9AA2B3]">
                      {isVirtualCamLive
                        ? `Running · Nexus Virtual Camera (${outputConfig.width}×${outputConfig.height} @ ${outputConfig.fps} FPS)`
                        : 'Output device is stopped'}
                    </div>
                  </div>
                </div>
              </section>
            </div>
          </>
        )}

        {/* Expandable Diagnostics Drawer */}
        {!isFullscreen && diagnosticsOpen && (
          <section className="mt-2 h-[150px] shrink-0 bg-[#15181E] border border-[#2A2F39] rounded-lg flex flex-col overflow-hidden">
            <div className="h-8 shrink-0 bg-[#1A1E25] border-b border-[#2A2F39] px-3 flex items-center justify-between">
              <div className="flex items-center gap-2">
                <Activity className="w-3.5 h-3.5 text-[#9AA2B3]" />
                <span className="text-[12px] font-semibold">Diagnostics</span>
              </div>
              <div className="flex items-center gap-1">
                <button
                  type="button"
                  onClick={() => {
                    const text = diagnostics
                      .map((d) => `[${d.timestamp}] ${d.message}`)
                      .join('\n');
                    navigator.clipboard?.writeText(text).catch(() => {});
                  }}
                  title="Copy log"
                  className="w-6 h-6 rounded flex items-center justify-center text-[#9AA2B3] hover:bg-[#272C36] hover:text-[#E9ECF2] cursor-pointer"
                >
                  <Copy className="w-3 h-3" />
                </button>
                <button
                  type="button"
                  onClick={() => setDiagnostics([])}
                  title="Clear log"
                  className="w-6 h-6 rounded flex items-center justify-center text-[#9AA2B3] hover:bg-[#272C36] hover:text-[#E9ECF2] cursor-pointer"
                >
                  <Eraser className="w-3 h-3" />
                </button>
                <button
                  type="button"
                  onClick={() => setDiagnosticsOpen(false)}
                  title="Close"
                  className="w-6 h-6 rounded flex items-center justify-center text-[#9AA2B3] hover:bg-[#272C36] hover:text-[#E9ECF2] cursor-pointer"
                >
                  <X className="w-3 h-3" />
                </button>
              </div>
            </div>
            <div className="flex-1 overflow-y-auto px-3 py-1.5 font-mono text-[11px] text-[#9AA2B3] space-y-0.5 select-text">
              {diagnostics.length === 0 ? (
                <div className="text-[#687082]">No diagnostic events logged yet.</div>
              ) : (
                diagnostics.map((entry) => (
                  <div
                    key={entry.id}
                    className={
                      entry.level === 'error'
                        ? 'text-[#F04B5C]'
                        : entry.level === 'warn'
                          ? 'text-[#F2B52E]'
                          : 'text-[#9AA2B3]'
                    }
                  >
                    [{entry.timestamp}] {entry.message}
                  </div>
                ))
              )}
            </div>
          </section>
        )}
      </div>

      {/* Status Bar */}
      {!isFullscreen && (
        <footer className="h-[30px] shrink-0 mt-2 bg-[#1A1E25] border-t border-[#2A2F39] px-3 flex items-center justify-between text-[11.5px]">
          <div className="flex items-center gap-2 min-w-0">
            <span
              className={`w-2 h-2 rounded-full shrink-0 ${
                connectionState === NexusConnectionState.Running
                  ? 'bg-[#34C77B]'
                  : connectionState === NexusConnectionState.Faulted
                    ? 'bg-[#F04B5C]'
                    : 'bg-[#F2B52E]'
              }`}
            />
            <span className="text-[#9AA2B3] truncate">{statusMessage}</span>
          </div>
          <div className="flex items-center gap-4 text-[#687082] shrink-0 font-mono">
            <span>
              {outputConfig.width} × {outputConfig.height} · {outputConfig.fps} FPS
            </span>
            <span>v{updater.installedVersion}</span>
          </div>
        </footer>
      )}

      {/* Settings Modal */}
      <SettingsModal
        open={settingsOpen}
        initialTab={settingsTab}
        outputConfig={outputConfig}
        selectedCamera={activeCameraObj}
        cameraFormats={cameraFormats}
        isVirtualCamLive={isVirtualCamLive}
        virtualStream={virtualStream}
        updater={updater}
        onClose={() => setSettingsOpen(false)}
        onChangeOutputConfig={handleChangeOutputConfig}
        onCheckUpdates={() => void handleCheckUpdates()}
        onDownloadUpdate={() => void handleDownloadUpdate()}
        onCancelDownload={handleCancelDownload}
        onInstallAndRestart={handleInstallAndRestart}
        onToggleAutoCheck={(enabled) => {
          saveAutoCheckUpdates(enabled);
          setUpdater((prev) => ({ ...prev, autoCheck: enabled }));
        }}
        onVerifyLocalMsi={handleVerifyLocalMsi}
      />
    </div>
  );
}

export default App;
