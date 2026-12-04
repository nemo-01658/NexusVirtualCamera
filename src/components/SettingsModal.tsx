import React, { useEffect, useRef, useState } from 'react';
import {
  AlertTriangle,
  CheckCircle2,
  Download,
  FileCheck2,
  Info,
  RefreshCw,
  RotateCcw,
  Settings,
  ShieldCheck,
  X,
} from 'lucide-react';
import {
  CameraDeviceModel,
  CameraFormatModel,
  OutputResolutionConfig,
  ResolutionPresetId,
  UpdaterState,
} from '../types/nexus';
import { RESOLUTION_PRESETS, sanitizeResolution } from '../services/sceneStore';
import { compareVersions, computeSha256Hex, formatBytes } from '../services/updaterService';

interface SettingsModalProps {
  open: boolean;
  initialTab: 'video' | 'output' | 'updates';
  outputConfig: OutputResolutionConfig;
  selectedCamera: CameraDeviceModel | null;
  cameraFormats: CameraFormatModel[];
  isVirtualCamLive: boolean;
  virtualStream: MediaStream | null;
  updater: UpdaterState;
  onClose: () => void;
  onChangeOutputConfig: (next: OutputResolutionConfig) => void;
  onCheckUpdates: () => void;
  onDownloadUpdate: () => void;
  onCancelDownload: () => void;
  onInstallAndRestart: () => void;
  onToggleAutoCheck: (enabled: boolean) => void;
  onVerifyLocalMsi: (fileName: string, sha256: string, size: number) => void;
}

export const SettingsModal: React.FC<SettingsModalProps> = ({
  open,
  initialTab,
  outputConfig,
  selectedCamera,
  cameraFormats,
  isVirtualCamLive,
  virtualStream,
  updater,
  onClose,
  onChangeOutputConfig,
  onCheckUpdates,
  onDownloadUpdate,
  onCancelDownload,
  onInstallAndRestart,
  onToggleAutoCheck,
  onVerifyLocalMsi,
}) => {
  const [activeTab, setActiveTab] = useState<'video' | 'output' | 'updates'>(initialTab);
  const [customWidth, setCustomWidth] = useState(String(outputConfig.width));
  const [customHeight, setCustomHeight] = useState(String(outputConfig.height));
  const [resolutionError, setResolutionError] = useState<string | null>(null);
  const monitorVideoRef = useRef<HTMLVideoElement>(null);
  const fileVerifyRef = useRef<HTMLInputElement>(null);

  useEffect(() => {
    if (open) {
      setActiveTab(initialTab);
      setCustomWidth(String(outputConfig.width));
      setCustomHeight(String(outputConfig.height));
      setResolutionError(null);
    }
  }, [open, initialTab, outputConfig.width, outputConfig.height]);

  useEffect(() => {
    const vid = monitorVideoRef.current;
    if (!vid) return;
    if (open && activeTab === 'output' && isVirtualCamLive && virtualStream) {
      vid.srcObject = virtualStream;
      vid.play().catch(() => {});
    } else {
      vid.srcObject = null;
    }
  }, [open, activeTab, isVirtualCamLive, virtualStream]);

  if (!open) return null;

  const handlePresetChange = (presetId: ResolutionPresetId) => {
    setResolutionError(null);
    if (presetId === 'custom') {
      onChangeOutputConfig({ ...outputConfig, preset: 'custom' });
      return;
    }
    const found = RESOLUTION_PRESETS.find((p) => p.id === presetId);
    if (found) {
      setCustomWidth(String(found.width));
      setCustomHeight(String(found.height));
      onChangeOutputConfig({
        ...outputConfig,
        preset: found.id,
        width: found.width,
        height: found.height,
      });
    }
  };

  const handleApplyCustomResolution = () => {
    const check = sanitizeResolution(Number(customWidth), Number(customHeight));
    if (!check.valid) {
      setResolutionError(check.reason || 'Unsupported resolution.');
      return;
    }
    setResolutionError(null);
    setCustomWidth(String(check.width));
    setCustomHeight(String(check.height));
    const matchingPreset = RESOLUTION_PRESETS.find((p) => p.width === check.width && p.height === check.height);
    onChangeOutputConfig({
      ...outputConfig,
      preset: matchingPreset ? matchingPreset.id : 'custom',
      width: check.width,
      height: check.height,
    });
  };

  const handleVerifyLocalFile = async (e: React.ChangeEvent<HTMLInputElement>) => {
    const file = e.target.files?.[0];
    e.target.value = '';
    if (!file) return;
    const buffer = await file.arrayBuffer();
    const hash = await computeSha256Hex(buffer);
    onVerifyLocalMsi(file.name, hash, file.size);
  };

  const hasNewerVersion =
    updater.latestRelease !== null &&
    compareVersions(updater.latestRelease.version, updater.installedVersion) > 0;

  const progressPct =
    updater.totalBytes > 0 ? Math.min(100, Math.round((updater.progressBytes / updater.totalBytes) * 100)) : 0;

  const liveTrackSettings = virtualStream?.getVideoTracks()[0]?.getSettings();

  return (
    <div
      className="fixed inset-0 z-50 flex items-center justify-center bg-[#050608]/75 p-6 backdrop-blur-xs"
      onClick={(e) => {
        if (e.target === e.currentTarget) onClose();
      }}
    >
      <div className="w-full max-w-[840px] max-h-[600px] h-full bg-[#15181E] border border-[#3A404D] rounded-[10px] shadow-2xl flex flex-col overflow-hidden">
        {/* Header */}
        <div className="h-12 px-4 bg-[#1A1E25] border-b border-[#2A2F39] flex items-center justify-between shrink-0">
          <div className="flex items-center gap-2.5">
            <Settings className="w-4 h-4 text-[#9AA2B3]" />
            <span className="text-[15px] font-semibold text-[#E9ECF2]">Settings</span>
          </div>
          <button
            type="button"
            onClick={onClose}
            title="Close (Esc)"
            className="w-8 h-8 rounded-[5px] flex items-center justify-center text-[#9AA2B3] hover:bg-[#272C36] hover:text-[#E9ECF2] cursor-pointer"
          >
            <X className="w-4 h-4" />
          </button>
        </div>

        {/* Body */}
        <div className="flex flex-1 min-h-0">
          {/* Sidebar */}
          <div className="w-[172px] bg-[#1A1E25] border-r border-[#2A2F39] p-2.5 flex flex-col gap-1 shrink-0">
            {(
              [
                { id: 'video', label: 'Video & Canvas' },
                { id: 'output', label: 'Output' },
                { id: 'updates', label: 'Updates', badge: hasNewerVersion },
              ] as const
            ).map((tab) => {
              const selected = activeTab === tab.id;
              return (
                <button
                  key={tab.id}
                  type="button"
                  onClick={() => setActiveTab(tab.id)}
                  className={`relative flex items-center justify-between px-3 py-2 rounded-[5px] text-[12.5px] font-semibold text-left transition-colors cursor-pointer ${
                    selected
                      ? 'bg-[#3D7BFD]/15 text-[#E9ECF2]'
                      : 'text-[#9AA2B3] hover:bg-[#272C36] hover:text-[#E9ECF2]'
                  }`}
                >
                  {selected && (
                    <span className="absolute left-0 top-1.5 bottom-1.5 w-[3px] rounded-r bg-[#3D7BFD]" />
                  )}
                  <span>{tab.label}</span>
                  {'badge' in tab && tab.badge && (
                    <span className="w-2 h-2 rounded-full bg-[#3D7BFD]" title="Update available" />
                  )}
                </button>
              );
            })}
          </div>

          {/* Content */}
          <div className="flex-1 overflow-y-auto p-6">
            {activeTab === 'video' && (
              <div className="space-y-5">
                <div>
                  <h2 className="text-[16px] font-semibold text-[#E9ECF2]">Video & Canvas Output</h2>
                  <p className="text-[11.5px] text-[#687082] mt-1">
                    Configure the virtual camera canvas size, frame rate, and aspect ratio handling.
                  </p>
                </div>

                <div>
                  <div className="text-[11px] font-semibold text-[#9AA2B3] tracking-wide mb-1.5">
                    ACTIVE CAMERA INPUT
                  </div>
                  <div className="text-[12.5px] text-[#E9ECF2]">
                    {selectedCamera ? selectedCamera.displayName : 'No camera currently selected'}
                  </div>
                  {cameraFormats.length > 0 && (
                    <div className="text-[11px] text-[#687082] mt-1">
                      Reported capabilities: {cameraFormats.map((f) => f.displayName).join(' · ')}
                    </div>
                  )}
                </div>

                <div className="grid grid-cols-1 sm:grid-cols-2 gap-4">
                  <div>
                    <label className="block text-[11px] font-semibold text-[#9AA2B3] tracking-wide mb-1.5">
                      OUTPUT RESOLUTION
                    </label>
                    <select
                      value={outputConfig.preset}
                      onChange={(e) => handlePresetChange(e.target.value as ResolutionPresetId)}
                      className="w-full h-8 px-2.5 rounded-[5px] bg-[#101318] border border-[#3A404D] text-[#E9ECF2] text-[12.5px] focus:outline-none focus:border-[#3D7BFD]"
                    >
                      {RESOLUTION_PRESETS.map((preset) => (
                        <option key={preset.id} value={preset.id}>
                          {preset.label}
                        </option>
                      ))}
                      <option value="custom">Custom width × height</option>
                    </select>
                  </div>

                  <div>
                    <label className="block text-[11px] font-semibold text-[#9AA2B3] tracking-wide mb-1.5">
                      FRAME RATE
                    </label>
                    <select
                      value={outputConfig.fps}
                      onChange={(e) =>
                        onChangeOutputConfig({ ...outputConfig, fps: Number(e.target.value) || 30 })
                      }
                      className="w-full h-8 px-2.5 rounded-[5px] bg-[#101318] border border-[#3A404D] text-[#E9ECF2] text-[12.5px] focus:outline-none focus:border-[#3D7BFD]"
                    >
                      <option value={15}>15 FPS</option>
                      <option value={24}>24 FPS</option>
                      <option value={30}>30 FPS</option>
                      <option value={60}>60 FPS</option>
                    </select>
                  </div>
                </div>

                {/* Custom resolution fields */}
                <div className="bg-[#1E222A] border border-[#2A2F39] rounded-[6px] p-3.5 space-y-3">
                  <div className="flex items-center justify-between">
                    <span className="text-[11px] font-semibold text-[#9AA2B3] tracking-wide">
                      CUSTOM CANVAS DIMENSIONS (PX)
                    </span>
                    <span className="text-[11px] font-mono text-[#687082]">
                      Active: {outputConfig.width} × {outputConfig.height}
                    </span>
                  </div>
                  <div className="flex items-center gap-2.5">
                    <input
                      type="number"
                      min={160}
                      max={3840}
                      step={2}
                      value={customWidth}
                      onChange={(e) => setCustomWidth(e.target.value)}
                      placeholder="Width"
                      className="w-28 h-8 px-2.5 rounded-[5px] bg-[#101318] border border-[#3A404D] text-[#E9ECF2] font-mono text-[12px] focus:outline-none focus:border-[#3D7BFD]"
                    />
                    <span className="text-[#687082]">×</span>
                    <input
                      type="number"
                      min={120}
                      max={2160}
                      step={2}
                      value={customHeight}
                      onChange={(e) => setCustomHeight(e.target.value)}
                      placeholder="Height"
                      className="w-28 h-8 px-2.5 rounded-[5px] bg-[#101318] border border-[#3A404D] text-[#E9ECF2] font-mono text-[12px] focus:outline-none focus:border-[#3D7BFD]"
                    />
                    <button
                      type="button"
                      onClick={handleApplyCustomResolution}
                      className="h-8 px-3 rounded-[5px] bg-[#3D7BFD] hover:bg-[#5A90FF] text-white text-[12px] font-semibold cursor-pointer"
                    >
                      Apply
                    </button>
                  </div>
                  {resolutionError && (
                    <div className="text-[11.5px] text-[#F04B5C] flex items-center gap-1.5">
                      <AlertTriangle className="w-3.5 h-3.5 shrink-0" />
                      <span>{resolutionError}</span>
                    </div>
                  )}
                </div>

                <label className="flex items-center gap-2.5 cursor-pointer">
                  <input
                    type="checkbox"
                    checked={outputConfig.preventDistortion}
                    onChange={(e) =>
                      onChangeOutputConfig({ ...outputConfig, preventDistortion: e.target.checked })
                    }
                    className="accent-[#3D7BFD] w-4 h-4"
                  />
                  <span className="text-[12.5px] text-[#E9ECF2]">
                    Maintain source aspect ratios inside bounding boxes (prevent stretching and distortion)
                  </span>
                </label>

                <div className="bg-[#1E222A] border border-[#2A2F39] rounded-[6px] p-3 flex items-start gap-2.5">
                  <Info className="w-4 h-4 text-[#5A90FF] shrink-0 mt-0.5" />
                  <p className="text-[12px] text-[#9AA2B3]">
                    Changing output resolution immediately updates the live canvas and virtual camera stream dimensions while preserving aspect ratios.
                  </p>
                </div>
              </div>
            )}

            {activeTab === 'output' && (
              <div className="space-y-5">
                <div>
                  <h2 className="text-[16px] font-semibold text-[#E9ECF2]">Output</h2>
                  <p className="text-[11.5px] text-[#687082] mt-1">
                    Virtual camera composited stream published by Nexus.
                  </p>
                </div>

                <div className="grid grid-cols-2 gap-4">
                  <div>
                    <div className="text-[11px] font-semibold text-[#9AA2B3] tracking-wide mb-1">
                      DEVICE NAME
                    </div>
                    <div className="text-[12.5px] text-[#E9ECF2]">Nexus Virtual Camera</div>
                  </div>
                  <div>
                    <div className="text-[11px] font-semibold text-[#9AA2B3] tracking-wide mb-1">
                      STREAM STATUS
                    </div>
                    <div className="text-[12.5px] text-[#E9ECF2]">
                      {isVirtualCamLive
                        ? `Live (${liveTrackSettings?.width ?? outputConfig.width} × ${
                            liveTrackSettings?.height ?? outputConfig.height
                          } @ ${Math.round(liveTrackSettings?.frameRate ?? outputConfig.fps)} FPS)`
                        : 'Stopped'}
                    </div>
                  </div>
                </div>

                <div className="bg-[#101318] border border-[#2A2F39] rounded-[6px] p-3">
                  <div className="text-[11px] font-semibold text-[#9AA2B3] tracking-wide mb-2">
                    LIVE OUTPUT FEED MONITOR
                  </div>
                  {isVirtualCamLive && virtualStream ? (
                    <video
                      ref={monitorVideoRef}
                      autoPlay
                      muted
                      playsInline
                      className="w-full max-h-[230px] bg-black rounded border border-[#2A2F39] object-contain"
                    />
                  ) : (
                    <div className="h-[140px] flex items-center justify-center text-[12px] text-[#687082] border border-dashed border-[#2A2F39] rounded">
                      Start Virtual Camera to inspect the live composited output feed.
                    </div>
                  )}
                </div>

                <p className="text-[11.5px] text-[#687082]">
                  Both camera devices and video-file scenes composite through this output stream and switch seamlessly without stopping the virtual camera.
                </p>
              </div>
            )}

            {activeTab === 'updates' && (
              <div className="space-y-4">
                <div className="flex items-start justify-between gap-4">
                  <div>
                    <h2 className="text-[16px] font-semibold text-[#E9ECF2]">Auto Updates</h2>
                    <p className="text-[11.5px] text-[#687082] mt-1">
                      Automatically detects GitHub releases, downloads the MSI installer with SHA-256 verification, and preserves scenes and settings.
                    </p>
                  </div>
                  <button
                    type="button"
                    onClick={onCheckUpdates}
                    disabled={updater.status === 'checking' || updater.status === 'downloading'}
                    className="h-8 px-3 rounded-[5px] bg-[#1E222A] hover:bg-[#272C36] border border-[#3A404D] text-[#E9ECF2] text-[12px] font-semibold flex items-center gap-1.5 disabled:opacity-40 cursor-pointer shrink-0"
                  >
                    <RefreshCw className={`w-3.5 h-3.5 ${updater.status === 'checking' ? 'animate-spin' : ''}`} />
                    <span>{updater.status === 'checking' ? 'Checking...' : 'Check now'}</span>
                  </button>
                </div>

                {/* Version & Auto-check card */}
                <div className="bg-[#1E222A] border border-[#2A2F39] rounded-[6px] p-3.5 flex flex-wrap items-center justify-between gap-3">
                  <div>
                    <div className="text-[11px] font-semibold text-[#9AA2B3]">INSTALLED VERSION</div>
                    <div className="text-[13.5px] font-mono font-semibold text-[#E9ECF2] mt-0.5">
                      v{updater.installedVersion}
                    </div>
                    {updater.lastCheckedAt && (
                      <div className="text-[11px] text-[#687082] mt-0.5">
                        Last checked: {new Date(updater.lastCheckedAt).toLocaleTimeString()}
                      </div>
                    )}
                  </div>
                  <label className="flex items-center gap-2 cursor-pointer text-[12px] text-[#E9ECF2]">
                    <input
                      type="checkbox"
                      checked={updater.autoCheck}
                      onChange={(e) => onToggleAutoCheck(e.target.checked)}
                      className="accent-[#3D7BFD] w-4 h-4"
                    />
                    <span>Automatically check for updates</span>
                  </label>
                </div>

                {/* Release Detection Status */}
                {updater.latestRelease && (
                  <div className="bg-[#1E222A] border border-[#3A404D] rounded-[6px] p-4 space-y-3">
                    <div className="flex items-center justify-between gap-2">
                      <div>
                        <div className="flex items-center gap-2">
                          <span className="text-[13.5px] font-semibold text-[#E9ECF2]">
                            {updater.latestRelease.name}
                          </span>
                          {hasNewerVersion ? (
                            <span className="px-2 py-0.5 rounded bg-[#3D7BFD]/20 text-[#5A90FF] text-[10.5px] font-bold">
                              UPDATE AVAILABLE
                            </span>
                          ) : (
                            <span className="px-2 py-0.5 rounded bg-[#34C77B]/20 text-[#34C77B] text-[10.5px] font-bold">
                              UP TO DATE
                            </span>
                          )}
                        </div>
                        <div className="text-[11px] text-[#687082] mt-0.5">
                          Release tag: {updater.latestRelease.tagName}
                          {updater.latestRelease.publishedAt
                            ? ` · Published ${new Date(updater.latestRelease.publishedAt).toLocaleDateString()}`
                            : ''}
                        </div>
                      </div>
                      {updater.latestRelease.asset && (
                        <div className="text-right text-[11px] font-mono text-[#9AA2B3]">
                          <div>{updater.latestRelease.asset.name}</div>
                          <div>{formatBytes(updater.latestRelease.asset.size)}</div>
                        </div>
                      )}
                    </div>

                    {updater.latestRelease.body && (
                      <div className="text-[11.5px] text-[#9AA2B3] bg-[#101318] border border-[#2A2F39] rounded p-2.5 max-h-24 overflow-y-auto whitespace-pre-wrap">
                        {updater.latestRelease.body}
                      </div>
                    )}

                    {/* Download Progress */}
                    {(updater.status === 'downloading' || updater.status === 'verifying') && (
                      <div className="space-y-1.5">
                        <div className="flex items-center justify-between text-[11.5px]">
                          <span className="text-[#E9ECF2] font-medium">
                            {updater.status === 'verifying'
                              ? 'Verifying SHA-256 integrity...'
                              : `Downloading installer (${progressPct}%)`}
                          </span>
                          <span className="font-mono text-[#9AA2B3]">
                            {formatBytes(updater.progressBytes)}
                            {updater.totalBytes > 0 ? ` / ${formatBytes(updater.totalBytes)}` : ''}
                            {updater.speedBps > 0 ? ` · ${formatBytes(updater.speedBps)}/s` : ''}
                          </span>
                        </div>
                        <div className="w-full h-2 rounded-full bg-[#101318] overflow-hidden border border-[#2A2F39]">
                          <div
                            className="h-full bg-[#3D7BFD] transition-all duration-150"
                            style={{ width: `${progressPct}%` }}
                          />
                        </div>
                      </div>
                    )}

                    {/* Integrity Status */}
                    {updater.computedSha256 && (
                      <div
                        className={`rounded p-2.5 border text-[11.5px] flex items-start gap-2 ${
                          updater.signatureStatus === 'mismatch'
                            ? 'bg-[#F04B5C]/15 border-[#F04B5C] text-[#FFD0D5]'
                            : updater.signatureStatus === 'verified-sha256'
                              ? 'bg-[#34C77B]/15 border-[#34C77B] text-[#E9ECF2]'
                              : 'bg-[#101318] border-[#3A404D] text-[#9AA2B3]'
                        }`}
                      >
                        <ShieldCheck className="w-4 h-4 shrink-0 mt-0.5" />
                        <div className="min-w-0">
                          <div className="font-semibold">
                            {updater.signatureStatus === 'verified-sha256'
                              ? 'SHA-256 checksum verified'
                              : updater.signatureStatus === 'mismatch'
                                ? 'SHA-256 verification failed — installer rejected'
                                : 'SHA-256 computed (no expected digest published in release)'}
                          </div>
                          <div className="font-mono text-[10.5px] break-all opacity-90 mt-0.5">
                            Computed: {updater.computedSha256}
                          </div>
                          {updater.expectedSha256 && (
                            <div className="font-mono text-[10.5px] break-all opacity-90">
                              Expected: {updater.expectedSha256}
                            </div>
                          )}
                        </div>
                      </div>
                    )}

                    {/* Action Buttons */}
                    <div className="flex flex-wrap items-center gap-2 pt-1">
                      {updater.status === 'downloading' ? (
                        <button
                          type="button"
                          onClick={onCancelDownload}
                          className="h-8 px-3 rounded-[5px] bg-[#26F04B5C] border border-[#F04B5C] text-[#FFD0D5] text-[12px] font-semibold cursor-pointer"
                        >
                          Cancel download
                        </button>
                      ) : updater.status === 'ready-to-install' ? (
                        <>
                          <button
                            type="button"
                            onClick={onInstallAndRestart}
                            className="h-8 px-3.5 rounded-[5px] bg-[#34C77B] hover:bg-[#2eb36d] text-[#08090C] text-[12px] font-bold flex items-center gap-1.5 cursor-pointer"
                          >
                            <RotateCcw className="w-3.5 h-3.5" />
                            <span>Apply update & restart</span>
                          </button>
                          {updater.downloadedBlobUrl && updater.downloadedFileName && (
                            <a
                              href={updater.downloadedBlobUrl}
                              download={updater.downloadedFileName}
                              className="h-8 px-3 rounded-[5px] bg-[#101318] border border-[#3A404D] text-[#E9ECF2] text-[12px] font-semibold flex items-center gap-1.5"
                            >
                              <Download className="w-3.5 h-3.5" />
                              <span>Save verified MSI</span>
                            </a>
                          )}
                        </>
                      ) : (
                        hasNewerVersion && (
                          <button
                            type="button"
                            onClick={onDownloadUpdate}
                            className="h-8 px-3.5 rounded-[5px] bg-[#3D7BFD] hover:bg-[#5A90FF] text-white text-[12px] font-semibold flex items-center gap-1.5 cursor-pointer"
                          >
                            <Download className="w-3.5 h-3.5" />
                            <span>Download update ({updater.latestRelease.tagName})</span>
                          </button>
                        )
                      )}

                      <a
                        href={updater.latestRelease.htmlUrl}
                        target="_blank"
                        rel="noreferrer"
                        className="h-8 px-3 rounded-[5px] border border-[#3A404D] text-[#9AA2B3] hover:text-[#E9ECF2] text-[12px] font-semibold flex items-center"
                      >
                        View on GitHub
                      </a>
                    </div>
                  </div>
                )}

                {updater.status === 'installed' && (
                  <div className="bg-[#34C77B]/15 border border-[#34C77B] rounded-[6px] p-3 flex items-center gap-2 text-[12px] text-[#E9ECF2]">
                    <CheckCircle2 className="w-4 h-4 text-[#34C77B] shrink-0" />
                    <span>Updated to v{updater.installedVersion}. All scenes, source positions, and settings were preserved.</span>
                  </div>
                )}

                {updater.errorMessage && (
                  <div className="bg-[#F04B5C]/15 border border-[#F04B5C] rounded-[6px] p-3 flex items-start gap-2 text-[12px] text-[#FFD0D5]">
                    <AlertTriangle className="w-4 h-4 text-[#F04B5C] shrink-0 mt-0.5" />
                    <div className="space-y-1">
                      <div>{updater.errorMessage}</div>
                      {updater.latestRelease?.asset && (
                        <a
                          href={updater.latestRelease.asset.downloadUrl}
                          target="_blank"
                          rel="noreferrer"
                          className="inline-block underline text-[#E9ECF2]"
                        >
                          Direct MSI download link
                        </a>
                      )}
                    </div>
                  </div>
                )}

                {/* Local MSI SHA-256 Verifier */}
                <div className="bg-[#101318] border border-[#2A2F39] rounded-[6px] p-3 flex items-center justify-between gap-3">
                  <div>
                    <div className="text-[12px] font-semibold text-[#E9ECF2]">Verify local MSI package</div>
                    <div className="text-[11px] text-[#687082]">
                      Compute SHA-256 digest of a downloaded NexusVirtualCamera-Setup.msi file.
                    </div>
                  </div>
                  <input
                    ref={fileVerifyRef}
                    type="file"
                    accept=".msi,.exe,.zip"
                    onChange={handleVerifyLocalFile}
                    className="hidden"
                  />
                  <button
                    type="button"
                    onClick={() => fileVerifyRef.current?.click()}
                    className="h-8 px-3 rounded-[5px] bg-[#1E222A] hover:bg-[#272C36] border border-[#3A404D] text-[#E9ECF2] text-[12px] font-semibold flex items-center gap-1.5 cursor-pointer shrink-0"
                  >
                    <FileCheck2 className="w-3.5 h-3.5" />
                    <span>Verify file</span>
                  </button>
                </div>
              </div>
            )}
          </div>
        </div>
      </div>
    </div>
  );
};
