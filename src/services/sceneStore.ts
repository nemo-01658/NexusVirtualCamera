import { CameraSceneModel, OutputResolutionConfig, ResolutionPresetId, SceneSourceItem } from '../types/nexus';

const SCENES_STORAGE_KEY = 'nexus-virtual-camera:scenes:v2';
const ACTIVE_SCENE_KEY = 'nexus-virtual-camera:active-scene:v2';
const OUTPUT_CONFIG_KEY = 'nexus-virtual-camera:output-config:v2';
const VERSION_STORAGE_KEY = 'nexus-virtual-camera:installed-version';
const AUTO_CHECK_KEY = 'nexus-virtual-camera:auto-check-updates';

export const DEFAULT_APP_VERSION = (import.meta.env.VITE_APP_VERSION as string | undefined) || '0.1.5';

export const RESOLUTION_PRESETS: Array<{ id: ResolutionPresetId; label: string; width: number; height: number }> = [
  { id: '640x480', label: '640 × 480 (SD 4:3)', width: 640, height: 480 },
  { id: '1280x720', label: '1280 × 720 (HD 16:9)', width: 1280, height: 720 },
  { id: '1920x1080', label: '1920 × 1080 (Full HD 16:9)', width: 1920, height: 1080 },
  { id: '2560x1440', label: '2560 × 1440 (QHD 16:9)', width: 2560, height: 1440 },
];

export const DEFAULT_OUTPUT_CONFIG: OutputResolutionConfig = {
  preset: '1920x1080',
  width: 1920,
  height: 1080,
  fps: 30,
  preventDistortion: true,
};

export function sanitizeResolution(
  width: number,
  height: number
): { valid: boolean; width: number; height: number; reason?: string } {
  const w = Math.round(Number(width));
  const h = Math.round(Number(height));
  if (!Number.isFinite(w) || !Number.isFinite(h)) {
    return { valid: false, width: 1920, height: 1080, reason: 'Width and height must be valid numbers.' };
  }
  if (w < 160 || h < 120) {
    return { valid: false, width: 1920, height: 1080, reason: 'Minimum supported resolution is 160 × 120.' };
  }
  if (w > 3840 || h > 2160) {
    return { valid: false, width: 1920, height: 1080, reason: 'Maximum supported resolution is 3840 × 2160 (4K).' };
  }
  // Ensure even dimensions for hardware/WebRTC video encoders
  const evenW = w % 2 === 0 ? w : w - 1;
  const evenH = h % 2 === 0 ? h : h - 1;
  return { valid: true, width: evenW, height: evenH };
}

export function createDefaultScene(name = 'Default scene'): CameraSceneModel {
  return {
    id: crypto.randomUUID(),
    name,
    sources: [],
    audioVolume: 1,
    isMuted: false,
  };
}

export function loadScenes(): CameraSceneModel[] {
  try {
    const raw = localStorage.getItem(SCENES_STORAGE_KEY);
    if (!raw) return [createDefaultScene('Default scene')];
    const parsed = JSON.parse(raw) as CameraSceneModel[];
    if (!Array.isArray(parsed) || parsed.length === 0) {
      return [createDefaultScene('Default scene')];
    }
    return parsed.map((scene) => ({
      id: scene.id || crypto.randomUUID(),
      name: scene.name || 'Untitled scene',
      audioVolume: typeof scene.audioVolume === 'number' ? Math.max(0, Math.min(1, scene.audioVolume)) : 1,
      isMuted: Boolean(scene.isMuted),
      sources: Array.isArray(scene.sources)
        ? scene.sources.map((src: SceneSourceItem) => ({
            ...src,
            visible: src.visible !== false,
            x: Number.isFinite(src.x) ? src.x : 0,
            y: Number.isFinite(src.y) ? src.y : 0,
            width: Number.isFinite(src.width) && src.width > 16 ? src.width : 1280,
            height: Number.isFinite(src.height) && src.height > 16 ? src.height : 720,
            audioVolume: typeof src.audioVolume === 'number' ? Math.max(0, Math.min(1, src.audioVolume)) : 1,
            isMuted: Boolean(src.isMuted),
            // Object URLs from prior sessions cannot survive page reload unless restored from IndexedDB
            videoObjectUrl: undefined,
            videoMissing: src.kind === 'video' && Boolean(src.videoFileName) && !src.videoStorageKey,
          }))
        : [],
    }));
  } catch {
    return [createDefaultScene('Default scene')];
  }
}

export function saveScenes(scenes: CameraSceneModel[]): void {
  try {
    const serializable = scenes.map((scene) => ({
      ...scene,
      sources: scene.sources.map(({ videoObjectUrl: _omit, ...rest }) => rest),
    }));
    localStorage.setItem(SCENES_STORAGE_KEY, JSON.stringify(serializable));
  } catch {
    // Ignore storage quota errors
  }
}

export function loadActiveSceneId(scenes: CameraSceneModel[]): string {
  try {
    const saved = localStorage.getItem(ACTIVE_SCENE_KEY);
    if (saved && scenes.some((s) => s.id === saved)) return saved;
  } catch {
    // ignore
  }
  return scenes[0]?.id ?? '';
}

export function saveActiveSceneId(sceneId: string): void {
  try {
    localStorage.setItem(ACTIVE_SCENE_KEY, sceneId);
  } catch {
    // ignore
  }
}

export function loadOutputConfig(): OutputResolutionConfig {
  try {
    const raw = localStorage.getItem(OUTPUT_CONFIG_KEY);
    if (!raw) return DEFAULT_OUTPUT_CONFIG;
    const parsed = JSON.parse(raw) as Partial<OutputResolutionConfig>;
    const sanitized = sanitizeResolution(parsed.width ?? 1920, parsed.height ?? 1080);
    const fps = [15, 24, 30, 60].includes(Number(parsed.fps)) ? Number(parsed.fps) : 30;
    return {
      preset: parsed.preset ?? '1920x1080',
      width: sanitized.width,
      height: sanitized.height,
      fps,
      preventDistortion: parsed.preventDistortion !== false,
    };
  } catch {
    return DEFAULT_OUTPUT_CONFIG;
  }
}

export function saveOutputConfig(config: OutputResolutionConfig): void {
  try {
    localStorage.setItem(OUTPUT_CONFIG_KEY, JSON.stringify(config));
  } catch {
    // ignore
  }
}

export function loadInstalledVersion(): string {
  try {
    return localStorage.getItem(VERSION_STORAGE_KEY) || DEFAULT_APP_VERSION;
  } catch {
    return DEFAULT_APP_VERSION;
  }
}

export function saveInstalledVersion(version: string): void {
  try {
    localStorage.setItem(VERSION_STORAGE_KEY, version);
  } catch {
    // ignore
  }
}

export function loadAutoCheckUpdates(): boolean {
  try {
    const raw = localStorage.getItem(AUTO_CHECK_KEY);
    return raw === null ? true : raw === 'true';
  } catch {
    return true;
  }
}

export function saveAutoCheckUpdates(enabled: boolean): void {
  try {
    localStorage.setItem(AUTO_CHECK_KEY, String(enabled));
  } catch {
    // ignore
  }
}
