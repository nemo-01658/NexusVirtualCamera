import { CameraDeviceModel, CameraFormatModel } from '../types/nexus';

const VIDEO_DB_NAME = 'nexus-virtual-camera-media';
const VIDEO_STORE_NAME = 'videos';
const MAX_PERSIST_BYTES = 80 * 1024 * 1024; // 80 MB IndexedDB safety cap

function openMediaDb(): Promise<IDBDatabase> {
  return new Promise((resolve, reject) => {
    if (typeof indexedDB === 'undefined') {
      reject(new Error('IndexedDB unavailable'));
      return;
    }
    const req = indexedDB.open(VIDEO_DB_NAME, 1);
    req.onupgradeneeded = () => {
      const db = req.result;
      if (!db.objectStoreNames.contains(VIDEO_STORE_NAME)) {
        db.createObjectStore(VIDEO_STORE_NAME);
      }
    };
    req.onsuccess = () => resolve(req.result);
    req.onerror = () => reject(req.error ?? new Error('Failed to open media store'));
  });
}

export async function saveVideoBlob(key: string, file: Blob): Promise<boolean> {
  if (file.size > MAX_PERSIST_BYTES) return false;
  try {
    const db = await openMediaDb();
    await new Promise<void>((resolve, reject) => {
      const tx = db.transaction(VIDEO_STORE_NAME, 'readwrite');
      tx.objectStore(VIDEO_STORE_NAME).put(file, key);
      tx.oncomplete = () => resolve();
      tx.onerror = () => reject(tx.error);
    });
    db.close();
    return true;
  } catch {
    return false;
  }
}

export async function loadVideoBlobUrl(key: string): Promise<string | null> {
  try {
    const db = await openMediaDb();
    const blob = await new Promise<Blob | undefined>((resolve, reject) => {
      const tx = db.transaction(VIDEO_STORE_NAME, 'readonly');
      const req = tx.objectStore(VIDEO_STORE_NAME).get(key);
      req.onsuccess = () => resolve(req.result as Blob | undefined);
      req.onerror = () => reject(req.error);
    });
    db.close();
    if (!blob) return null;
    return URL.createObjectURL(blob);
  } catch {
    return null;
  }
}

export async function deleteVideoBlob(key: string): Promise<void> {
  try {
    const db = await openMediaDb();
    await new Promise<void>((resolve, reject) => {
      const tx = db.transaction(VIDEO_STORE_NAME, 'readwrite');
      tx.objectStore(VIDEO_STORE_NAME).delete(key);
      tx.oncomplete = () => resolve();
      tx.onerror = () => reject(tx.error);
    });
    db.close();
  } catch {
    // ignore
  }
}

export async function enumerateCameraDevices(requestPermissionIfNeeded = false): Promise<{
  devices: CameraDeviceModel[];
  permissionDenied: boolean;
  needsPermission: boolean;
}> {
  if (!navigator.mediaDevices?.enumerateDevices) {
    return { devices: [], permissionDenied: false, needsPermission: false };
  }

  let permissionDenied = false;
  let permissionAlreadyGranted = false;

  if (navigator.permissions?.query) {
    try {
      const perm = await navigator.permissions.query({ name: 'camera' as PermissionName });
      if (perm.state === 'granted') permissionAlreadyGranted = true;
      if (perm.state === 'denied') permissionDenied = true;
    } catch {
      // Some browsers do not support querying 'camera' permission
    }
  }

  let initial = await navigator.mediaDevices.enumerateDevices();
  let initialVideoInputs = initial.filter((d) => d.kind === 'videoinput');
  const hasMaskedLabels = initialVideoInputs.some((d) => !d.label?.trim() || !d.deviceId);

  if (
    (requestPermissionIfNeeded || (permissionAlreadyGranted && hasMaskedLabels)) &&
    navigator.mediaDevices.getUserMedia
  ) {
    try {
      const tempStream = await navigator.mediaDevices.getUserMedia({ video: true, audio: false });
      tempStream.getTracks().forEach((t) => t.stop());
      permissionDenied = false;
      initial = await navigator.mediaDevices.enumerateDevices();
      initialVideoInputs = initial.filter((d) => d.kind === 'videoinput');
    } catch (err) {
      if (
        err instanceof DOMException &&
        (err.name === 'NotAllowedError' || err.name === 'PermissionDeniedError')
      ) {
        permissionDenied = true;
      }
    }
  }

  const seen = new Set<string>();
  const devices: CameraDeviceModel[] = [];
  let unnamedIndex = 1;

  for (const device of initialVideoInputs) {
    const id = device.deviceId || `default-camera-${unnamedIndex}`;
    if (seen.has(id)) continue;
    seen.add(id);
    const label = device.label?.trim() || `Camera ${unnamedIndex} (grant access to reveal name)`;
    if (label.toLowerCase().includes('nexus virtual camera')) continue;
    devices.push({ id, displayName: label });
    unnamedIndex++;
  }

  const needsPermission =
    !permissionDenied &&
    initialVideoInputs.length > 0 &&
    initialVideoInputs.every((d) => !d.label?.trim());

  return { devices, permissionDenied, needsPermission };
}

export async function openCameraStream(
  deviceId: string,
  preferredWidth = 1280,
  preferredHeight = 720,
  preferredFps = 30
): Promise<{ stream: MediaStream; formats: CameraFormatModel[] }> {
  if (!navigator.mediaDevices?.getUserMedia) {
    throw new Error('Browser media capture API is not available in this context.');
  }

  const hasExactId = Boolean(deviceId && !deviceId.startsWith('default-camera-'));
  const constraints: MediaStreamConstraints = {
    audio: false,
    video: hasExactId
      ? {
          deviceId: { exact: deviceId },
          width: { ideal: preferredWidth },
          height: { ideal: preferredHeight },
          frameRate: { ideal: preferredFps },
        }
      : {
          width: { ideal: preferredWidth },
          height: { ideal: preferredHeight },
          frameRate: { ideal: preferredFps },
        },
  };

  let stream: MediaStream;
  try {
    stream = await navigator.mediaDevices.getUserMedia(constraints);
  } catch {
    // Fallback without resolution/fps constraints (required for OBS Virtual Camera & some virtual drivers)
    stream = await navigator.mediaDevices.getUserMedia({
      audio: false,
      video: hasExactId ? { deviceId: { exact: deviceId } } : true,
    });
  }
  const track = stream.getVideoTracks()[0];
  const settings = track?.getSettings();
  const caps = typeof track?.getCapabilities === 'function' ? track.getCapabilities() : undefined;

  const detectedFormats: CameraFormatModel[] = [];
  const candidateSizes: Array<[number, number]> = [
    [640, 480],
    [1280, 720],
    [1920, 1080],
    [2560, 1440],
  ];

  const maxW = caps?.width?.max ?? settings?.width ?? 1920;
  const maxH = caps?.height?.max ?? settings?.height ?? 1080;
  const fps = Math.round(settings?.frameRate ?? preferredFps);

  for (const [w, h] of candidateSizes) {
    if (w <= maxW && h <= maxH) {
      detectedFormats.push({
        width: w,
        height: h,
        framesPerSecond: fps,
        displayName: `${w} × ${h}`,
        fpsDisplayName: `${fps} FPS`,
      });
    }
  }

  if (settings?.width && settings?.height && !detectedFormats.some((f) => f.width === settings.width && f.height === settings.height)) {
    detectedFormats.push({
      width: settings.width,
      height: settings.height,
      framesPerSecond: fps,
      displayName: `${settings.width} × ${settings.height}`,
      fpsDisplayName: `${fps} FPS`,
    });
  }

  detectedFormats.sort((a, b) => a.width - b.width || a.height - b.height);
  return { stream, formats: detectedFormats };
}

export function drawContainedMedia(
  ctx: CanvasRenderingContext2D,
  media: CanvasImageSource,
  mediaW: number,
  mediaH: number,
  targetX: number,
  targetY: number,
  targetW: number,
  targetH: number,
  preventDistortion: boolean
): void {
  if (mediaW <= 0 || mediaH <= 0 || targetW <= 0 || targetH <= 0) return;

  if (!preventDistortion) {
    ctx.drawImage(media, targetX, targetY, targetW, targetH);
    return;
  }

  const mediaAspect = mediaW / mediaH;
  const boxAspect = targetW / targetH;
  let drawW = targetW;
  let drawH = targetH;
  let drawX = targetX;
  let drawY = targetY;

  if (mediaAspect > boxAspect) {
    drawW = targetW;
    drawH = targetW / mediaAspect;
    drawY = targetY + (targetH - drawH) / 2;
  } else {
    drawH = targetH;
    drawW = targetH * mediaAspect;
    drawX = targetX + (targetW - drawW) / 2;
  }

  ctx.drawImage(media, drawX, drawY, drawW, drawH);
}
