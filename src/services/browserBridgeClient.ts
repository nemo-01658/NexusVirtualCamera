export interface DesktopBridgeStatus {
  connected: boolean;
  streaming: boolean;
  port: number | null;
  deviceName?: string;
  framesSent: number;
  error?: string;
}

const PROBE_PORTS = [47821, 47822, 47823, 47824, 47825];
const MAGIC = 0x5242584e; // 'NXBR'

export async function probeDesktopBridgePort(): Promise<number | null> {
  for (const port of PROBE_PORTS) {
    try {
      const controller = new AbortController();
      const timer = window.setTimeout(() => controller.abort(), 500);
      const res = await fetch(`http://127.0.0.1:${port}/status`, {
        signal: controller.signal,
        mode: 'cors',
      });
      window.clearTimeout(timer);
      if (res.ok) {
        const data = (await res.json()) as { ok?: boolean; port?: number };
        if (data?.ok) return data.port ?? port;
      }
    } catch {
      // Probe next loopback port
    }
  }
  return null;
}

export class DesktopBrowserBridgeClient {
  private ws: WebSocket | null = null;
  private worker: Worker | null = null;
  private workerUrl: string | null = null;
  private video: HTMLVideoElement | null = null;
  private canvas: HTMLCanvasElement;
  private ctx: CanvasRenderingContext2D | null;
  private encoder = new TextEncoder();
  private encodingBusy = false;
  private activeSourceId = '';
  private activeDisplayName = '';
  private framesSent = 0;
  private activePort: number | null = null;
  private onStatus?: (status: DesktopBridgeStatus) => void;

  constructor(onStatus?: (status: DesktopBridgeStatus) => void) {
    this.onStatus = onStatus;
    this.canvas = document.createElement('canvas');
    this.ctx = this.canvas.getContext('2d', { alpha: false });
  }

  private emit(partial: Partial<DesktopBridgeStatus>) {
    this.onStatus?.({
      connected: this.ws?.readyState === WebSocket.OPEN,
      streaming: Boolean(this.worker && this.video),
      port: this.activePort,
      deviceName: this.activeDisplayName || undefined,
      framesSent: this.framesSent,
      ...partial,
    });
  }

  async startStreaming(
    stream: MediaStream,
    sourceId: string,
    displayName: string,
    width = 1280,
    height = 720,
    fps = 30
  ): Promise<void> {
    this.stop();

    const port = (await probeDesktopBridgePort()) ?? 47821;
    this.activePort = port;
    this.activeSourceId = sourceId.slice(0, 48);
    this.activeDisplayName = displayName;
    this.framesSent = 0;

    const video = document.createElement('video');
    video.muted = true;
    video.playsInline = true;
    video.autoplay = true;
    video.srcObject = stream;
    await video.play().catch(() => {});
    this.video = video;

    await new Promise<void>((resolve, reject) => {
      const ws = new WebSocket(`ws://127.0.0.1:${port}/ws`);
      ws.binaryType = 'arraybuffer';
      const timeout = window.setTimeout(() => {
        if (ws.readyState !== WebSocket.OPEN) {
          try {
            ws.close();
          } catch {
            // ignore
          }
          reject(
            new Error(
              'Nexus Virtual Camera Desktop App is not running or bridge port 47821 is unreachable.'
            )
          );
        }
      }, 2500);

      ws.onopen = () => {
        window.clearTimeout(timeout);
        this.ws = ws;
        ws.send(
          JSON.stringify({
            type: 'hello',
            sourceId: this.activeSourceId,
            displayName: this.activeDisplayName,
          })
        );
        this.emit({ connected: true, streaming: true, error: undefined });
        resolve();
      };

      ws.onclose = () => {
        window.clearTimeout(timeout);
        this.ws = null;
        this.emit({ connected: false, streaming: false });
      };

      ws.onerror = () => {
        window.clearTimeout(timeout);
      };
    });

    const intervalMs = Math.max(15, Math.round(1000 / Math.max(10, Math.min(60, fps))));
    const workerBlob = new Blob([`setInterval(() => postMessage(1), ${intervalMs});`], {
      type: 'application/javascript',
    });
    this.workerUrl = URL.createObjectURL(workerBlob);
    this.worker = new Worker(this.workerUrl);
    this.worker.onmessage = () => {
      void this.captureAndSend(width, height);
    };
    this.emit({ connected: true, streaming: true });
  }

  private async captureAndSend(targetW: number, targetH: number): Promise<void> {
    if (
      this.encodingBusy ||
      !this.video ||
      !this.ctx ||
      !this.ws ||
      this.ws.readyState !== WebSocket.OPEN
    ) {
      return;
    }
    if (this.ws.bufferedAmount > 1024 * 1024) return;

    const vw = this.video.videoWidth;
    const vh = this.video.videoHeight;
    if (!vw || !vh) return;

    this.encodingBusy = true;
    try {
      const outW = targetW || vw;
      const outH = targetH || vh;
      if (this.canvas.width !== outW || this.canvas.height !== outH) {
        this.canvas.width = outW;
        this.canvas.height = outH;
      }

      this.ctx.fillStyle = '#000000';
      this.ctx.fillRect(0, 0, outW, outH);
      const scale = Math.min(outW / vw, outH / vh);
      const dw = Math.round(vw * scale);
      const dh = Math.round(vh * scale);
      this.ctx.drawImage(
        this.video,
        Math.round((outW - dw) / 2),
        Math.round((outH - dh) / 2),
        dw,
        dh
      );

      const blob = await new Promise<Blob | null>((resolve) =>
        this.canvas.toBlob(resolve, 'image/jpeg', 0.85)
      );
      if (!blob || !this.ws || this.ws.readyState !== WebSocket.OPEN) return;

      const jpeg = new Uint8Array(await blob.arrayBuffer());
      const idBytes = this.encoder.encode(this.activeSourceId);
      const nameBytes = this.encoder.encode(this.activeDisplayName);
      const packet = new Uint8Array(16 + idBytes.length + nameBytes.length + jpeg.length);
      const view = new DataView(packet.buffer);
      view.setUint32(0, MAGIC, true);
      view.setUint16(4, idBytes.length, true);
      view.setUint16(6, nameBytes.length, true);
      view.setUint32(8, outW, true);
      view.setUint32(12, outH, true);
      packet.set(idBytes, 16);
      packet.set(nameBytes, 16 + idBytes.length);
      packet.set(jpeg, 16 + idBytes.length + nameBytes.length);

      this.ws.send(packet);
      this.framesSent++;
      if (this.framesSent === 1 || this.framesSent % 30 === 0) {
        this.emit({ connected: true, streaming: true });
      }
    } finally {
      this.encodingBusy = false;
    }
  }

  stop(): void {
    if (this.worker) {
      this.worker.terminate();
      this.worker = null;
    }
    if (this.workerUrl) {
      URL.revokeObjectURL(this.workerUrl);
      this.workerUrl = null;
    }
    if (this.ws && this.ws.readyState === WebSocket.OPEN && this.activeSourceId) {
      try {
        this.ws.send(JSON.stringify({ type: 'bye', sourceId: this.activeSourceId }));
      } catch {
        // ignore
      }
    }
    if (this.ws) {
      try {
        this.ws.close();
      } catch {
        // ignore
      }
      this.ws = null;
    }
    if (this.video) {
      this.video.srcObject = null;
      this.video = null;
    }
    this.activeSourceId = '';
    this.activeDisplayName = '';
    this.emit({ connected: false, streaming: false });
  }
}
