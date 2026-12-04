import React, { useEffect, useMemo, useRef, useState } from 'react';
import {
  ArrowDown,
  ArrowLeft,
  ArrowRight,
  ArrowUp,
  Camera,
  Film,
  Layers,
  Maximize,
  Minimize,
  MoveHorizontal,
  MoveVertical,
  Scan,
  Trash2,
} from 'lucide-react';
import {
  CameraSceneModel,
  NexusConnectionState,
  OutputResolutionConfig,
  SceneSourceItem,
} from '../types/nexus';
import { drawContainedMedia } from '../services/mediaPipeline';

interface CanvasPreviewProps {
  scene: CameraSceneModel;
  outputConfig: OutputResolutionConfig;
  cameraStreams: Record<string, MediaStream>;
  selectedSourceId: string | null;
  connectionState: NexusConnectionState;
  isVirtualCamLive: boolean;
  isFullscreen: boolean;
  onSelectSource: (sourceId: string | null) => void;
  onUpdateSource: (sourceId: string, patch: Partial<SceneSourceItem>, persist?: boolean) => void;
  onCommitSourceChange: () => void;
  onMoveSourceOrder: (sourceId: string, direction: 'up' | 'down' | 'front' | 'back') => void;
  onDeleteSource: (sourceId: string) => void;
  onToggleFullscreen: () => void;
  onVideoDimensions: (sourceId: string, width: number, height: number) => void;
  onVirtualStreamReady: (stream: MediaStream | null) => void;
  onDiagnostic: (message: string, level?: 'info' | 'warn' | 'error') => void;
}

type HandleDir = 'nw' | 'n' | 'ne' | 'e' | 'se' | 's' | 'sw' | 'w';

interface DragSession {
  mode: 'move' | 'resize';
  handle?: HandleDir;
  sourceId: string;
  startClientX: number;
  startClientY: number;
  origX: number;
  origY: number;
  origW: number;
  origH: number;
}

export const CanvasPreview: React.FC<CanvasPreviewProps> = ({
  scene,
  outputConfig,
  cameraStreams,
  selectedSourceId,
  connectionState,
  isVirtualCamLive,
  isFullscreen,
  onSelectSource,
  onUpdateSource,
  onCommitSourceChange,
  onMoveSourceOrder,
  onDeleteSource,
  onToggleFullscreen,
  onVideoDimensions,
  onVirtualStreamReady,
  onDiagnostic,
}) => {
  const hostRef = useRef<HTMLDivElement>(null);
  const canvasRef = useRef<HTMLCanvasElement>(null);
  const mediaElementsRef = useRef<Map<string, HTMLVideoElement>>(new Map());
  const virtualStreamRef = useRef<MediaStream | null>(null);

  const [hostSize, setHostSize] = useState({ width: 960, height: 540 });
  const [dragSession, setDragSession] = useState<DragSession | null>(null);
  const [activeMediaCount, setActiveMediaCount] = useState(0);

  // Measure available preview viewport to fit canvas with exact aspect ratio
  useEffect(() => {
    const el = hostRef.current;
    if (!el) return;
    const update = () => {
      const rect = el.getBoundingClientRect();
      setHostSize({
        width: Math.max(120, rect.width - 24),
        height: Math.max(120, rect.height - 24),
      });
    };
    update();
    const ro = new ResizeObserver(update);
    ro.observe(el);
    return () => ro.disconnect();
  }, []);

  const stageSize = useMemo(() => {
    const canvasAspect = outputConfig.width / outputConfig.height;
    const hostAspect = hostSize.width / hostSize.height;
    if (hostAspect > canvasAspect) {
      const h = hostSize.height;
      return { width: Math.max(100, h * canvasAspect), height: Math.max(60, h) };
    } else {
      const w = hostSize.width;
      return { width: Math.max(100, w), height: Math.max(60, w / canvasAspect) };
    }
  }, [hostSize, outputConfig.width, outputConfig.height]);

  const scaleX = stageSize.width / outputConfig.width;
  const scaleY = stageSize.height / outputConfig.height;

  // Manage backing HTMLVideoElements for camera and video sources in the active scene
  useEffect(() => {
    const map = mediaElementsRef.current;
    const activeIds = new Set(scene.sources.map((s) => s.id));

    // Clean up removed sources
    for (const [id, videoEl] of map.entries()) {
      if (!activeIds.has(id)) {
        videoEl.pause();
        videoEl.srcObject = null;
        videoEl.removeAttribute('src');
        videoEl.load();
        map.delete(id);
      }
    }

    for (const source of scene.sources) {
      let videoEl = map.get(source.id);
      if (!videoEl) {
        videoEl = document.createElement('video');
        videoEl.playsInline = true;
        videoEl.autoplay = true;
        videoEl.crossOrigin = 'anonymous';
        map.set(source.id, videoEl);
      }

      if (source.kind === 'camera') {
        const stream = source.cameraId ? cameraStreams[source.cameraId] : undefined;
        videoEl.muted = true;
        videoEl.loop = false;
        if (stream && videoEl.srcObject !== stream) {
          videoEl.srcObject = stream;
          videoEl.play().catch(() => {});
        } else if (!stream && videoEl.srcObject) {
          videoEl.srcObject = null;
        }
      } else if (source.kind === 'video') {
        videoEl.srcObject = null;
        videoEl.loop = true;
        const effectiveVol = scene.isMuted || source.isMuted ? 0 : Math.max(0, Math.min(1, scene.audioVolume * source.audioVolume));
        videoEl.volume = effectiveVol;
        videoEl.muted = effectiveVol === 0;

        if (source.videoObjectUrl) {
          if (videoEl.getAttribute('data-url') !== source.videoObjectUrl) {
            videoEl.setAttribute('data-url', source.videoObjectUrl);
            videoEl.src = source.videoObjectUrl;
            videoEl.onloadedmetadata = () => {
              if (videoEl && videoEl.videoWidth > 0 && videoEl.videoHeight > 0) {
                onVideoDimensions(source.id, videoEl.videoWidth, videoEl.videoHeight);
              }
            };
            videoEl.play().catch((err) => {
              onDiagnostic(`Video playback auto-start notice (${source.name}): ${String(err)}`, 'warn');
            });
          }
        } else if (videoEl.src) {
          videoEl.removeAttribute('data-url');
          videoEl.removeAttribute('src');
          videoEl.load();
        }
      }
    }
  }, [scene.sources, scene.audioVolume, scene.isMuted, cameraStreams, onVideoDimensions, onDiagnostic]);

  // Dispose all media elements on unmount
  useEffect(() => {
    const map = mediaElementsRef.current;
    return () => {
      for (const videoEl of map.values()) {
        videoEl.pause();
        videoEl.srcObject = null;
        videoEl.removeAttribute('src');
      }
      map.clear();
    };
  }, []);

  // Real-time canvas compositing loop at selected resolution & FPS
  useEffect(() => {
    const canvas = canvasRef.current;
    if (!canvas) return;
    const ctx = canvas.getContext('2d');
    if (!ctx) return;

    let rafId = 0;
    let lastDraw = 0;
    const frameIntervalMs = 1000 / Math.max(1, outputConfig.fps);

    const renderFrame = (now: number) => {
      rafId = requestAnimationFrame(renderFrame);
      if (now - lastDraw < frameIntervalMs * 0.9) return;
      lastDraw = now;

      ctx.fillStyle = '#050608';
      ctx.fillRect(0, 0, outputConfig.width, outputConfig.height);

      // Subtle studio canvas grid when idle/editing and not outputting live
      if (!isVirtualCamLive && scene.sources.length === 0) {
        ctx.strokeStyle = 'rgba(255,255,255,0.03)';
        ctx.lineWidth = 1;
        const step = Math.max(40, Math.round(outputConfig.width / 16));
        for (let gx = step; gx < outputConfig.width; gx += step) {
          ctx.beginPath();
          ctx.moveTo(gx, 0);
          ctx.lineTo(gx, outputConfig.height);
          ctx.stroke();
        }
        for (let gy = step; gy < outputConfig.height; gy += step) {
          ctx.beginPath();
          ctx.moveTo(0, gy);
          ctx.lineTo(outputConfig.width, gy);
          ctx.stroke();
        }
      }

      let liveDrawingCount = 0;
      for (const source of scene.sources) {
        if (!source.visible) continue;
        const videoEl = mediaElementsRef.current.get(source.id);
        const hasVideoReady = videoEl && videoEl.readyState >= 2 && videoEl.videoWidth > 0 && videoEl.videoHeight > 0;

        if (hasVideoReady) {
          drawContainedMedia(
            ctx,
            videoEl,
            videoEl.videoWidth,
            videoEl.videoHeight,
            source.x,
            source.y,
            source.width,
            source.height,
            outputConfig.preventDistortion
          );
          liveDrawingCount++;
        } else {
          // Placeholder frame for disconnected/unassigned source box so user can still position & resize it on canvas
          ctx.save();
          ctx.fillStyle = source.kind === 'camera' ? 'rgba(61, 123, 253, 0.14)' : 'rgba(122, 77, 255, 0.14)';
          ctx.fillRect(source.x, source.y, source.width, source.height);
          ctx.strokeStyle = 'rgba(255, 255, 255, 0.18)';
          ctx.lineWidth = Math.max(2, Math.round(outputConfig.width / 640));
          ctx.strokeRect(source.x, source.y, source.width, source.height);

          ctx.fillStyle = '#E9ECF2';
          const fontSize = Math.max(16, Math.round(Math.min(source.width, source.height) * 0.08));
          ctx.font = `600 ${fontSize}px "Segoe UI", system-ui, sans-serif`;
          ctx.textAlign = 'center';
          ctx.textBaseline = 'middle';
          const label =
            source.kind === 'camera'
              ? source.cameraDisplayName || source.name
              : source.videoMissing
                ? `Missing video: ${source.videoFileName}`
                : source.videoFileName || source.name;
          ctx.fillText(label, source.x + source.width / 2, source.y + source.height / 2, Math.max(60, source.width - 24));
          ctx.restore();
        }
      }

      setActiveMediaCount((prev) => (prev !== liveDrawingCount ? liveDrawingCount : prev));
    };

    rafId = requestAnimationFrame(renderFrame);
    return () => cancelAnimationFrame(rafId);
  }, [scene.sources, outputConfig, isVirtualCamLive]);

  // Capture live virtual camera MediaStream from composited canvas
  useEffect(() => {
    const canvas = canvasRef.current;
    if (!isVirtualCamLive || !canvas || typeof canvas.captureStream !== 'function') {
      if (virtualStreamRef.current) {
        virtualStreamRef.current.getTracks().forEach((t) => t.stop());
        virtualStreamRef.current = null;
        onVirtualStreamReady(null);
      }
      return;
    }

    const stream = canvas.captureStream(outputConfig.fps);
    virtualStreamRef.current = stream;
    onVirtualStreamReady(stream);

    return () => {
      stream.getTracks().forEach((t) => t.stop());
      if (virtualStreamRef.current === stream) {
        virtualStreamRef.current = null;
      }
    };
  }, [isVirtualCamLive, outputConfig.width, outputConfig.height, outputConfig.fps, onVirtualStreamReady]);

  // Pointer drag / resize handling
  useEffect(() => {
    if (!dragSession) return;

    const handleMove = (e: PointerEvent) => {
      const dx = (e.clientX - dragSession.startClientX) / scaleX;
      const dy = (e.clientY - dragSession.startClientY) / scaleY;
      const minSize = 48;

      if (dragSession.mode === 'move') {
        let nextX = Math.round(dragSession.origX + dx);
        let nextY = Math.round(dragSession.origY + dy);

        // Gentle edge & center snapping (10px in canvas coords)
        const snap = 10;
        const centerX = (outputConfig.width - dragSession.origW) / 2;
        const centerY = (outputConfig.height - dragSession.origH) / 2;
        if (Math.abs(nextX) < snap) nextX = 0;
        if (Math.abs(nextY) < snap) nextY = 0;
        if (Math.abs(nextX + dragSession.origW - outputConfig.width) < snap) {
          nextX = outputConfig.width - dragSession.origW;
        }
        if (Math.abs(nextY + dragSession.origH - outputConfig.height) < snap) {
          nextY = outputConfig.height - dragSession.origH;
        }
        if (Math.abs(nextX - centerX) < snap) nextX = Math.round(centerX);
        if (Math.abs(nextY - centerY) < snap) nextY = Math.round(centerY);

        onUpdateSource(dragSession.sourceId, { x: nextX, y: nextY }, false);
        return;
      }

      // Resize mode
      const h = dragSession.handle!;
      let nx = dragSession.origX;
      let ny = dragSession.origY;
      let nw = dragSession.origW;
      let nh = dragSession.origH;

      const isCorner = h.length === 2;
      const aspect = dragSession.origW / Math.max(1, dragSession.origH);

      if (h.includes('e')) {
        nw = Math.max(minSize, Math.round(dragSession.origW + dx));
      }
      if (h.includes('s')) {
        nh = Math.max(minSize, Math.round(dragSession.origH + dy));
      }
      if (h.includes('w')) {
        const clampedW = Math.max(minSize, Math.round(dragSession.origW - dx));
        nx = dragSession.origX + (dragSession.origW - clampedW);
        nw = clampedW;
      }
      if (h.includes('n')) {
        const clampedH = Math.max(minSize, Math.round(dragSession.origH - dy));
        ny = dragSession.origY + (dragSession.origH - clampedH);
        nh = clampedH;
      }

      // Preserve aspect ratio on corner drag unless Shift is held
      if (isCorner && !e.shiftKey) {
        if (Math.abs(dx) >= Math.abs(dy)) {
          const targetH = Math.max(minSize, Math.round(nw / aspect));
          if (h.includes('n')) {
            ny = dragSession.origY + (dragSession.origH - targetH);
          }
          nh = targetH;
        } else {
          const targetW = Math.max(minSize, Math.round(nh * aspect));
          if (h.includes('w')) {
            nx = dragSession.origX + (dragSession.origW - targetW);
          }
          nw = targetW;
        }
      }

      onUpdateSource(dragSession.sourceId, { x: Math.round(nx), y: Math.round(ny), width: Math.round(nw), height: Math.round(nh) }, false);
    };

    const handleUp = () => {
      setDragSession(null);
      onCommitSourceChange();
    };

    window.addEventListener('pointermove', handleMove);
    window.addEventListener('pointerup', handleUp);
    return () => {
      window.removeEventListener('pointermove', handleMove);
      window.removeEventListener('pointerup', handleUp);
    };
  }, [dragSession, scaleX, scaleY, outputConfig.width, outputConfig.height, onUpdateSource, onCommitSourceChange]);

  const selectedSource = scene.sources.find((s) => s.id === selectedSourceId) ?? null;

  const nudgeSelected = (dx: number, dy: number) => {
    if (!selectedSource) return;
    onUpdateSource(selectedSource.id, { x: selectedSource.x + dx, y: selectedSource.y + dy }, true);
  };

  const alignSelected = (mode: 'center-h' | 'center-v' | 'fit' | 'fill') => {
    if (!selectedSource) return;
    if (mode === 'center-h') {
      onUpdateSource(selectedSource.id, { x: Math.round((outputConfig.width - selectedSource.width) / 2) }, true);
    } else if (mode === 'center-v') {
      onUpdateSource(selectedSource.id, { y: Math.round((outputConfig.height - selectedSource.height) / 2) }, true);
    } else if (mode === 'fit') {
      const natW = selectedSource.naturalWidth || selectedSource.width;
      const natH = selectedSource.naturalHeight || selectedSource.height;
      const srcAspect = natW / Math.max(1, natH);
      const canvasAspect = outputConfig.width / outputConfig.height;
      let w = outputConfig.width;
      let h = outputConfig.height;
      if (srcAspect > canvasAspect) {
        h = Math.round(w / srcAspect);
      } else {
        w = Math.round(h * srcAspect);
      }
      onUpdateSource(
        selectedSource.id,
        {
          x: Math.round((outputConfig.width - w) / 2),
          y: Math.round((outputConfig.height - h) / 2),
          width: w,
          height: h,
        },
        true
      );
    } else if (mode === 'fill') {
      onUpdateSource(
        selectedSource.id,
        { x: 0, y: 0, width: outputConfig.width, height: outputConfig.height },
        true
      );
    }
  };

  const handles: Array<{ dir: HandleDir; className: string; cursor: string }> = [
    { dir: 'nw', className: '-top-1.5 -left-1.5', cursor: 'nwse-resize' },
    { dir: 'n', className: '-top-1.5 left-1/2 -translate-x-1/2', cursor: 'ns-resize' },
    { dir: 'ne', className: '-top-1.5 -right-1.5', cursor: 'nesw-resize' },
    { dir: 'e', className: 'top-1/2 -right-1.5 -translate-y-1/2', cursor: 'ew-resize' },
    { dir: 'se', className: '-bottom-1.5 -right-1.5', cursor: 'nwse-resize' },
    { dir: 's', className: '-bottom-1.5 left-1/2 -translate-x-1/2', cursor: 'ns-resize' },
    { dir: 'sw', className: '-bottom-1.5 -left-1.5', cursor: 'nesw-resize' },
    { dir: 'w', className: 'top-1/2 -left-1.5 -translate-y-1/2', cursor: 'ew-resize' },
  ];

  return (
    <div
      ref={hostRef}
      className={`relative flex items-center justify-center bg-[#08090C] overflow-hidden select-none ${
        isFullscreen ? 'rounded-none border-0' : 'rounded-lg border border-[#2A2F39]'
      } w-full h-full`}
      onPointerDown={(e) => {
        if (e.target === e.currentTarget) {
          onSelectSource(null);
        }
      }}
      onDoubleClick={(e) => {
        if (e.target === e.currentTarget) {
          onToggleFullscreen();
        }
      }}
    >
      {/* Fitted Canvas Stage */}
      <div
        className="relative bg-black border border-white/15 shadow-2xl overflow-hidden"
        style={{ width: `${stageSize.width}px`, height: `${stageSize.height}px` }}
        onPointerDown={(e) => {
          if (e.target === canvasRef.current || e.target === e.currentTarget) {
            onSelectSource(null);
          }
        }}
      >
        <canvas
          ref={canvasRef}
          width={outputConfig.width}
          height={outputConfig.height}
          className="w-full h-full block"
        />

        {/* Interactive OBS-style Source Bounding Boxes */}
        <div
          className="absolute inset-0 pointer-events-none"
          onPointerDown={(e) => {
            if (e.target === e.currentTarget) onSelectSource(null);
          }}
        >
          {scene.sources.map((source, index) => {
            if (!source.visible) return null;
            const isSelected = source.id === selectedSourceId;
            const left = source.x * scaleX;
            const top = source.y * scaleY;
            const width = source.width * scaleX;
            const height = source.height * scaleY;

            return (
              <div
                key={source.id}
                style={{
                  left: `${left}px`,
                  top: `${top}px`,
                  width: `${width}px`,
                  height: `${height}px`,
                  zIndex: index + 1,
                }}
                onPointerDown={(e) => {
                  e.stopPropagation();
                  onSelectSource(source.id);
                  if (!source.locked) {
                    setDragSession({
                      mode: 'move',
                      sourceId: source.id,
                      startClientX: e.clientX,
                      startClientY: e.clientY,
                      origX: source.x,
                      origY: source.y,
                      origW: source.width,
                      origH: source.height,
                    });
                  }
                }}
                className={`absolute pointer-events-auto cursor-move transition-colors ${
                  isSelected
                    ? 'ring-2 ring-[#3D7BFD] bg-[#3D7BFD]/5'
                    : 'hover:ring-1 hover:ring-white/40'
                }`}
              >
                {isSelected && (
                  <>
                    <div className="absolute -top-6 left-0 flex items-center gap-1.5 bg-[#3D7BFD] text-white text-[10.5px] font-semibold px-2 py-0.5 rounded-t whitespace-nowrap shadow">
                      {source.kind === 'camera' ? <Camera className="w-3 h-3" /> : <Film className="w-3 h-3" />}
                      <span>{source.name}</span>
                      <span className="opacity-80 font-mono text-[10px]">
                        {source.width}×{source.height}
                      </span>
                    </div>

                    {!source.locked &&
                      handles.map((h) => (
                        <div
                          key={h.dir}
                          style={{ cursor: h.cursor }}
                          onPointerDown={(e) => {
                            e.stopPropagation();
                            setDragSession({
                              mode: 'resize',
                              handle: h.dir,
                              sourceId: source.id,
                              startClientX: e.clientX,
                              startClientY: e.clientY,
                              origX: source.x,
                              origY: source.y,
                              origW: source.width,
                              origH: source.height,
                            });
                          }}
                          className={`absolute w-3 h-3 bg-white border-2 border-[#3D7BFD] rounded-xs shadow ${h.className}`}
                        />
                      ))}
                  </>
                )}
              </div>
            );
          })}
        </div>

        {/* Empty State Placeholder inside Canvas */}
        {scene.sources.length === 0 && (
          <div className="absolute inset-0 flex flex-col items-center justify-center pointer-events-none px-6 text-center">
            <div className="w-16 h-16 rounded-full bg-[#1E222A] border border-[#3A404D] flex items-center justify-center mb-4">
              {connectionState === NexusConnectionState.Discovering || connectionState === NexusConnectionState.Starting ? (
                <div className="w-6 h-6 border-2 border-[#3D7BFD] border-t-transparent rounded-full animate-spin" />
              ) : (
                <Camera className="w-6 h-6 text-[#9AA2B3]" />
              )}
            </div>
            <div className="text-[16px] font-semibold text-[#E9ECF2]">Add a camera or video source</div>
            <div className="text-[12px] text-[#9AA2B3] mt-1.5 max-w-md">
              Add camera devices or video files in the Sources dock below, then drag and layer them directly on this canvas.
            </div>
          </div>
        )}
      </div>

      {/* Top Overlay Chips */}
      <div className="absolute top-3 left-3 right-3 flex items-center justify-between pointer-events-none z-30">
        <div className="pointer-events-auto flex items-center gap-2 bg-[#0B0D11]/85 border border-white/15 rounded-[5px] px-2.5 py-1 backdrop-blur-xs">
          <span
            className={`w-2 h-2 rounded-full ${
              isVirtualCamLive ? 'bg-[#F04B5C] animate-pulse' : 'bg-[#687082]'
            }`}
          />
          <span
            className={`text-[10.5px] font-bold tracking-wide ${
              isVirtualCamLive ? 'text-[#E9ECF2]' : 'text-[#9AA2B3]'
            }`}
          >
            {isVirtualCamLive ? 'LIVE' : 'PREVIEW'}
          </span>
          <span className="w-px h-3 bg-white/20" />
          <span className="text-[11.5px] text-[#E9ECF2] truncate max-w-[260px]">{scene.name}</span>
          <span className="text-[11px] text-[#9AA2B3]">
            · {scene.sources.length} {scene.sources.length === 1 ? 'source' : 'sources'}
            {activeMediaCount > 0 ? ` (${activeMediaCount} active)` : ''}
          </span>
        </div>

        <div className="pointer-events-auto flex items-center gap-1.5">
          <div className="bg-[#0B0D11]/85 border border-white/15 rounded-[5px] px-2.5 py-1 text-[11px] font-mono text-[#9AA2B3]">
            {outputConfig.width} × {outputConfig.height} · {outputConfig.fps} FPS
          </div>
          <button
            type="button"
            onClick={onToggleFullscreen}
            title={isFullscreen ? 'Exit fullscreen preview (F11)' : 'Fullscreen preview (F11)'}
            className="w-7 h-7 flex items-center justify-center rounded-[5px] bg-[#0B0D11]/85 border border-white/15 text-[#E9ECF2] hover:bg-[#272C36] transition-colors cursor-pointer"
          >
            {isFullscreen ? <Minimize className="w-3.5 h-3.5" /> : <Maximize className="w-3.5 h-3.5" />}
          </button>
        </div>
      </div>

      {/* Bottom Floating OBS Positioning & Layering Bar when a source is selected */}
      {selectedSource && (
        <div
          className="absolute bottom-3 left-1/2 -translate-x-1/2 z-30 flex flex-wrap items-center gap-1 bg-[#15181E]/95 border border-[#3A404D] rounded-md px-2 py-1 shadow-xl backdrop-blur-xs"
          onPointerDown={(e) => e.stopPropagation()}
        >
          <span className="text-[11px] font-semibold text-[#E9ECF2] px-1.5 truncate max-w-[130px]">
            {selectedSource.name}
          </span>
          <span className="text-[10.5px] font-mono text-[#9AA2B3] pr-1.5 border-r border-[#2A2F39]">
            {selectedSource.x},{selectedSource.y} · {selectedSource.width}×{selectedSource.height}
          </span>

          <button
            type="button"
            onClick={() => nudgeSelected(-10, 0)}
            title="Move left 10px (ArrowLeft)"
            className="p-1 rounded hover:bg-[#272C36] text-[#9AA2B3] hover:text-[#E9ECF2] cursor-pointer"
          >
            <ArrowLeft className="w-3.5 h-3.5" />
          </button>
          <button
            type="button"
            onClick={() => nudgeSelected(10, 0)}
            title="Move right 10px (ArrowRight)"
            className="p-1 rounded hover:bg-[#272C36] text-[#9AA2B3] hover:text-[#E9ECF2] cursor-pointer"
          >
            <ArrowRight className="w-3.5 h-3.5" />
          </button>
          <button
            type="button"
            onClick={() => nudgeSelected(0, -10)}
            title="Move up 10px (ArrowUp)"
            className="p-1 rounded hover:bg-[#272C36] text-[#9AA2B3] hover:text-[#E9ECF2] cursor-pointer"
          >
            <ArrowUp className="w-3.5 h-3.5" />
          </button>
          <button
            type="button"
            onClick={() => nudgeSelected(0, 10)}
            title="Move down 10px (ArrowDown)"
            className="p-1 rounded hover:bg-[#272C36] text-[#9AA2B3] hover:text-[#E9ECF2] cursor-pointer"
          >
            <ArrowDown className="w-3.5 h-3.5" />
          </button>

          <span className="w-px h-4 bg-[#2A2F39] mx-0.5" />

          <button
            type="button"
            onClick={() => alignSelected('center-h')}
            title="Center horizontally"
            className="p-1 rounded hover:bg-[#272C36] text-[#9AA2B3] hover:text-[#E9ECF2] cursor-pointer"
          >
            <MoveHorizontal className="w-3.5 h-3.5" />
          </button>
          <button
            type="button"
            onClick={() => alignSelected('center-v')}
            title="Center vertically"
            className="p-1 rounded hover:bg-[#272C36] text-[#9AA2B3] hover:text-[#E9ECF2] cursor-pointer"
          >
            <MoveVertical className="w-3.5 h-3.5" />
          </button>
          <button
            type="button"
            onClick={() => alignSelected('fit')}
            title="Fit source to canvas (preserve aspect ratio)"
            className="px-1.5 py-0.5 rounded hover:bg-[#272C36] text-[11px] font-medium text-[#9AA2B3] hover:text-[#E9ECF2] flex items-center gap-1 cursor-pointer"
          >
            <Scan className="w-3 h-3" />
            <span>Fit</span>
          </button>

          <span className="w-px h-4 bg-[#2A2F39] mx-0.5" />

          <button
            type="button"
            onClick={() => onMoveSourceOrder(selectedSource.id, 'up')}
            title="Bring forward (layer above)"
            className="px-1.5 py-0.5 rounded hover:bg-[#272C36] text-[11px] font-medium text-[#9AA2B3] hover:text-[#E9ECF2] flex items-center gap-1 cursor-pointer"
          >
            <Layers className="w-3 h-3" />
            <span>Up</span>
          </button>
          <button
            type="button"
            onClick={() => onMoveSourceOrder(selectedSource.id, 'down')}
            title="Send backward (layer below)"
            className="px-1.5 py-0.5 rounded hover:bg-[#272C36] text-[11px] font-medium text-[#9AA2B3] hover:text-[#E9ECF2] cursor-pointer"
          >
            Down
          </button>

          <span className="w-px h-4 bg-[#2A2F39] mx-0.5" />

          <button
            type="button"
            onClick={() => onDeleteSource(selectedSource.id)}
            title="Remove source from scene (Del)"
            className="p-1 rounded hover:bg-[#F04B5C]/20 text-[#9AA2B3] hover:text-[#F04B5C] cursor-pointer"
          >
            <Trash2 className="w-3.5 h-3.5" />
          </button>
        </div>
      )}
    </div>
  );
};
