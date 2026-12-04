import { UpdateAssetInfo, UpdateReleaseInfo } from '../types/nexus';

const GITHUB_RELEASES_API = 'https://api.github.com/repos/nemo-01658/NexusVirtualCamera/releases/latest';
const GITHUB_ALL_RELEASES_API = 'https://api.github.com/repos/nemo-01658/NexusVirtualCamera/releases';

interface GitHubAssetRaw {
  name: string;
  size: number;
  browser_download_url: string;
  digest?: string;
}

interface GitHubReleaseRaw {
  tag_name: string;
  name?: string;
  body?: string;
  html_url: string;
  published_at?: string;
  assets?: GitHubAssetRaw[];
}

export function normalizeVersion(raw: string): string {
  return raw.trim().replace(/^v/i, '').split('-')[0].split('+')[0];
}

export function compareVersions(a: string, b: string): number {
  const pa = normalizeVersion(a).split('.').map((n) => Number.parseInt(n, 10) || 0);
  const pb = normalizeVersion(b).split('.').map((n) => Number.parseInt(n, 10) || 0);
  const len = Math.max(pa.length, pb.length, 3);
  for (let i = 0; i < len; i++) {
    const va = pa[i] ?? 0;
    const vb = pb[i] ?? 0;
    if (va > vb) return 1;
    if (va < vb) return -1;
  }
  return 0;
}

function extractSha256FromText(text: string | undefined, assetName?: string): string | undefined {
  if (!text) return undefined;
  const lines = text.split(/\r?\n/);
  if (assetName) {
    const matchedLine = lines.find((line) => line.toLowerCase().includes(assetName.toLowerCase()));
    if (matchedLine) {
      const match = matchedLine.match(/\b([a-fA-F0-9]{64})\b/);
      if (match) return match[1].toLowerCase();
    }
  }
  const anyHash = text.match(/(?:sha[-_ ]?256|checksum)\s*[:=]\s*`?([a-fA-F0-9]{64})`?/i) || text.match(/\b([a-fA-F0-9]{64})\b/);
  return anyHash ? anyHash[1].toLowerCase() : undefined;
}

export async function fetchLatestRelease(signal?: AbortSignal): Promise<UpdateReleaseInfo> {
  const headers = { Accept: 'application/vnd.github+json' };
  let res = await fetch(GITHUB_RELEASES_API, { headers, signal });
  let release: GitHubReleaseRaw | null = null;

  if (res.ok) {
    release = (await res.json()) as GitHubReleaseRaw;
  } else if (res.status === 404) {
    // Fallback to all releases list if no release is marked latest
    res = await fetch(`${GITHUB_ALL_RELEASES_API}?per_page=5`, { headers, signal });
    if (!res.ok) {
      throw new Error(`Release server responded with HTTP ${res.status}.`);
    }
    const list = (await res.json()) as GitHubReleaseRaw[];
    if (!Array.isArray(list) || list.length === 0) {
      throw new Error('No published releases were found on GitHub.');
    }
    release = list[0];
  } else {
    throw new Error(`Update check failed (HTTP ${res.status}).`);
  }

  const msiAssetRaw =
    release.assets?.find((a) => a.name.toLowerCase().endsWith('.msi')) ||
    release.assets?.find((a) => a.name.toLowerCase().includes('setup'));

  let sha256: string | undefined;
  if (msiAssetRaw?.digest?.startsWith('sha256:')) {
    sha256 = msiAssetRaw.digest.slice('sha256:'.length).toLowerCase();
  }

  // Check if a .sha256 checksum asset was uploaded alongside the MSI
  if (!sha256 && release.assets) {
    const checksumAsset = release.assets.find((a) => /sha256|checksum/i.test(a.name));
    if (checksumAsset) {
      try {
        const sumRes = await fetch(checksumAsset.browser_download_url, { signal });
        if (sumRes.ok) {
          const sumText = await sumRes.text();
          sha256 = extractSha256FromText(sumText, msiAssetRaw?.name);
        }
      } catch {
        // Ignore CORS-blocked checksum fetch and fall back to release body
      }
    }
  }

  if (!sha256) {
    sha256 = extractSha256FromText(release.body, msiAssetRaw?.name);
  }

  const asset: UpdateAssetInfo | undefined = msiAssetRaw
    ? {
        name: msiAssetRaw.name,
        size: msiAssetRaw.size,
        downloadUrl: msiAssetRaw.browser_download_url,
        sha256,
      }
    : undefined;

  return {
    tagName: release.tag_name,
    version: normalizeVersion(release.tag_name),
    name: release.name || release.tag_name,
    body: release.body || '',
    htmlUrl: release.html_url,
    publishedAt: release.published_at,
    asset,
  };
}

export async function computeSha256Hex(buffer: ArrayBuffer): Promise<string> {
  const hashBuffer = await crypto.subtle.digest('SHA-256', buffer);
  return Array.from(new Uint8Array(hashBuffer))
    .map((b) => b.toString(16).padStart(2, '0'))
    .join('');
}

export interface DownloadProgress {
  receivedBytes: number;
  totalBytes: number;
  speedBps: number;
}

export async function downloadWithProgressAndHash(
  url: string,
  expectedSize: number,
  onProgress: (p: DownloadProgress) => void,
  signal?: AbortSignal
): Promise<{ blob: Blob; sha256: string }> {
  const response = await fetch(url, { signal });
  if (!response.ok) {
    throw new Error(`Download failed with HTTP ${response.status}.`);
  }

  const headerSize = Number(response.headers.get('content-length') || 0);
  const totalBytes = headerSize > 0 ? headerSize : expectedSize;

  if (!response.body) {
    const buffer = await response.arrayBuffer();
    onProgress({ receivedBytes: buffer.byteLength, totalBytes: buffer.byteLength, speedBps: buffer.byteLength });
    const sha256 = await computeSha256Hex(buffer);
    return { blob: new Blob([buffer], { type: 'application/x-msi' }), sha256 };
  }

  const reader = response.body.getReader();
  const chunks: Uint8Array[] = [];
  let receivedBytes = 0;
  const startedAt = performance.now();

  while (true) {
    const { done, value } = await reader.read();
    if (done) break;
    if (value) {
      chunks.push(value);
      receivedBytes += value.byteLength;
      const elapsedSec = Math.max(0.05, (performance.now() - startedAt) / 1000);
      onProgress({
        receivedBytes,
        totalBytes,
        speedBps: Math.round(receivedBytes / elapsedSec),
      });
    }
  }

  const combined = new Uint8Array(receivedBytes);
  let offset = 0;
  for (const chunk of chunks) {
    combined.set(chunk, offset);
    offset += chunk.byteLength;
  }

  const sha256 = await computeSha256Hex(combined.buffer);
  return { blob: new Blob([combined], { type: 'application/x-msi' }), sha256 };
}

export function formatBytes(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes <= 0) return '0 B';
  const units = ['B', 'KB', 'MB', 'GB'];
  const idx = Math.min(units.length - 1, Math.floor(Math.log(bytes) / Math.log(1024)));
  const value = bytes / Math.pow(1024, idx);
  return `${value.toFixed(idx === 0 ? 0 : 1)} ${units[idx]}`;
}
