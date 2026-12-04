export interface CameraDeviceModel {
  id: string;
  displayName: string;
}

export interface CameraFormatModel {
  width: number;
  height: number;
  framesPerSecond: number;
  displayName: string;
  fpsDisplayName: string;
}

export enum NexusConnectionState {
  Idle = 'Idle',
  Discovering = 'Discovering',
  InputReady = 'InputReady',
  Starting = 'Starting',
  Running = 'Running',
  ReconnectPending = 'ReconnectPending',
  Stopping = 'Stopping',
  Faulted = 'Faulted',
}

export type SourceKind = 'camera' | 'video';

export type ResolutionPresetId = '640x480' | '1280x720' | '1920x1080' | '2560x1440' | 'custom';

export interface OutputResolutionConfig {
  preset: ResolutionPresetId;
  width: number;
  height: number;
  fps: number;
  preventDistortion: boolean;
}

export interface SceneSourceItem {
  id: string;
  kind: SourceKind;
  name: string;
  visible: boolean;
  locked?: boolean;
  /** Position and size in output canvas coordinates (pixels) */
  x: number;
  y: number;
  width: number;
  height: number;
  /** Original intrinsic dimensions if known */
  naturalWidth?: number;
  naturalHeight?: number;
  /** Camera specific */
  cameraId?: string;
  cameraDisplayName?: string;
  /** Video specific */
  videoFileName?: string;
  videoFileSize?: number;
  videoStorageKey?: string;
  videoObjectUrl?: string;
  videoMissing?: boolean;
  /** Audio controls */
  audioVolume: number;
  isMuted: boolean;
}

export interface CameraSceneModel {
  id: string;
  name: string;
  sources: SceneSourceItem[];
  audioVolume: number;
  isMuted: boolean;
}

export interface UpdateAssetInfo {
  name: string;
  size: number;
  downloadUrl: string;
  sha256?: string;
}

export interface UpdateReleaseInfo {
  tagName: string;
  version: string;
  name: string;
  body: string;
  htmlUrl: string;
  publishedAt?: string;
  asset?: UpdateAssetInfo;
}

export type UpdaterStatus =
  | 'idle'
  | 'checking'
  | 'up-to-date'
  | 'available'
  | 'downloading'
  | 'verifying'
  | 'ready-to-install'
  | 'installing'
  | 'installed'
  | 'error';

export interface UpdaterState {
  installedVersion: string;
  autoCheck: boolean;
  status: UpdaterStatus;
  lastCheckedAt?: string;
  latestRelease: UpdateReleaseInfo | null;
  progressBytes: number;
  totalBytes: number;
  speedBps: number;
  computedSha256?: string;
  expectedSha256?: string;
  signatureStatus?: 'verified-sha256' | 'unverified-no-digest' | 'mismatch' | 'none';
  downloadedBlobUrl?: string;
  downloadedFileName?: string;
  errorMessage?: string;
}

export interface DiagnosticEntry {
  id: string;
  timestamp: string;
  level: 'info' | 'warn' | 'error';
  message: string;
}
