namespace AirBridge.Windows.Services;

public static class EmbeddedWebFallback
{
    public const string Html = """
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width, initial-scale=1" />
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data:; connect-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'" />
<title>AirBridge — Quick Share</title>
<style>
  :root { color-scheme: light; }
  body { margin: 0; font-family: 'Google Sans', Roboto, system-ui, -apple-system, sans-serif; background: #F8F9FA; color: #202124; padding: 16px; }
  .wrap { max-width: 520px; margin: 0 auto; }
  .card { background: #FFFFFF; border: 1px solid #DADCE0; border-radius: 20px; padding: 18px; margin-bottom: 14px; }
  .header { display: flex; align-items: center; gap: 12px; margin-bottom: 12px; }
  .logo { width: 38px; height: 38px; border-radius: 12px; background: #E8F0FE; color: #1A73E8; display: grid; place-items: center; font-weight: 700; font-size: 18px; }
  h1 { font-size: 20px; margin: 0; font-weight: 600; color: #202124; }
  p { margin: 2px 0 0; font-size: 13px; color: #5F6368; }
  h2 { font-size: 15px; font-weight: 600; margin: 0 0 12px; color: #202124; }
  input[type="text"], input[type="file"] { width: 100%; box-sizing: border-box; padding: 11px 14px; border-radius: 12px; border: 1px solid #DADCE0; background: #FFFFFF; color: #202124; margin-bottom: 10px; font-size: 14px; }
  input[type="text"]:focus { outline: 2px solid #1A73E8; border-color: transparent; }
  button { width: 100%; padding: 12px 18px; border: 0; border-radius: 20px; background: #1A73E8; color: #FFFFFF; font-weight: 600; font-size: 14px; cursor: pointer; }
  button.tonal { background: #E8F0FE; color: #1967D2; }
  .file-row { display: flex; justify-content: space-between; align-items: center; padding: 11px 0; border-bottom: 1px solid #F1F3F4; gap: 10px; }
  .file-row:last-child { border-bottom: 0; }
  .file-name { font-size: 14px; font-weight: 500; word-break: break-all; }
  .file-size { font-size: 12px; color: #5F6368; }
  a.dl { background: #E6F4EA; color: #137333; text-decoration: none; padding: 8px 14px; border-radius: 16px; font-size: 13px; font-weight: 600; white-space: nowrap; }
  .prog { height: 6px; background: #E8F0FE; border-radius: 99px; overflow: hidden; margin-top: 12px; display: none; }
  .prog > div { height: 100%; width: 0%; background: #1A73E8; transition: width .15s; }
  .status { font-size: 13px; margin-top: 10px; color: #5F6368; }
</style>
</head>
<body>
<div class="wrap">
  <div class="card">
    <div class="header">
      <div class="logo">⇄</div>
      <div>
        <h1>AirBridge</h1>
        <p>High-speed Wi-Fi transfer with your Windows PC</p>
      </div>
    </div>
    <input id="pin" type="text" placeholder="Pairing PIN (optional if disabled)" maxlength="12" />
    <button onclick="loadShared()">Connect & Refresh</button>
    <div id="connStatus" class="status"></div>
  </div>

  <div class="card">
    <h2>Send Files to Windows (4x Parallel Turbo)</h2>
    <input id="fileInput" type="file" multiple />
    <button class="tonal" onclick="uploadFiles()">Send Selected Files</button>
    <div id="progWrap" class="prog"><div id="progBar"></div></div>
    <div id="upStatus" class="status"></div>
  </div>

  <div class="card">
    <h2>Download from Windows</h2>
    <div id="fileList"><p>Loading shared files...</p></div>
  </div>
</div>
<script>
const params = new URLSearchParams(location.search);
if (params.get('pin')) document.getElementById('pin').value = params.get('pin');
function getPin() { return document.getElementById('pin').value.trim(); }

async function loadShared() {
  const pin = getPin();
  const cs = document.getElementById('connStatus');
  try {
    const infoRes = await fetch('/api/info', { headers: { 'X-AirBridge-Pin': pin } });
    if (!infoRes.ok) { cs.textContent = 'Invalid PIN or connection refused.'; return; }
    const info = await infoRes.json();
    cs.textContent = `Connected to ${info.device} (${info.band})`;

    const res = await fetch('/api/files', { headers: { 'X-AirBridge-Pin': pin } });
    const files = await res.json();
    const list = document.getElementById('fileList');
    if (!files.length) { list.innerHTML = '<p>No files currently queued on Windows.</p>'; return; }
    list.innerHTML = files.map(f =>
      `<div class="file-row"><div><div class="file-name">${escapeHtml(f.name)}</div><div class="file-size">${formatBytes(f.size)}</div></div><a class="dl" href="/api/files/${encodeURIComponent(f.id)}?pin=${encodeURIComponent(pin)}">Download</a></div>`
    ).join('');
  } catch (e) { cs.textContent = 'Connection error: ' + e.message; }
}

async function uploadFiles() {
  const pin = getPin();
  const input = document.getElementById('fileInput');
  const status = document.getElementById('upStatus');
  const wrap = document.getElementById('progWrap');
  const bar = document.getElementById('progBar');
  if (!input.files.length) { status.textContent = 'Select at least one file.'; return; }
  wrap.style.display = 'block';

  for (let i = 0; i < input.files.length; i++) {
    const file = input.files[i];
    const startMs = performance.now();
    bar.style.width = '0%';
    status.textContent = `Sending ${file.name} (${i + 1}/${input.files.length})...`;

    if (file.size >= 4 * 1024 * 1024) {
      await uploadParallelChunks(file, pin, (sent) => {
        const pct = Math.min(100, Math.round((sent / file.size) * 100));
        const secs = Math.max(0.1, (performance.now() - startMs) / 1000);
        const mbps = (sent / 1048576) / secs;
        bar.style.width = pct + '%';
        status.textContent = `Sending ${file.name}: ${pct}% (${mbps.toFixed(1)} MB/s)`;
      });
    } else {
      await uploadSingle(file, pin, (sent) => {
        const pct = Math.min(100, Math.round((sent / file.size) * 100));
        bar.style.width = pct + '%';
      });
    }
  }
  bar.style.width = '100%';
  status.textContent = `Sent ${input.files.length} file(s) successfully.`;
}

function uploadSingle(file, pin, onProg) {
  return new Promise((resolve, reject) => {
    const xhr = new XMLHttpRequest();
    xhr.open('POST', `/api/upload?pin=${encodeURIComponent(pin)}`);
    xhr.setRequestHeader('X-AirBridge-Pin', pin);
    xhr.setRequestHeader('X-File-Name', encodeURIComponent(file.name));
    xhr.setRequestHeader('X-File-Size', String(file.size));
    xhr.upload.onprogress = e => { if (e.lengthComputable) onProg(e.loaded); };
    xhr.onload = () => xhr.status >= 200 && xhr.status < 300 ? resolve() : reject(new Error(xhr.responseText || xhr.status));
    xhr.onerror = () => reject(new Error('Network error'));
    xhr.send(file);
  });
}

async function uploadParallelChunks(file, pin, onProg) {
  const initRes = await fetch('/api/upload-init', {
    method: 'POST',
    headers: {
      'X-AirBridge-Pin': pin,
      'X-File-Name': encodeURIComponent(file.name),
      'X-Total-Size': String(file.size)
    }
  });
  if (!initRes.ok) throw new Error('Init failed');
  const { transferId } = await initRes.json();

  const CHUNK_SIZE = 4 * 1024 * 1024;
  const CONCURRENCY = 4;
  let nextOffset = 0;
  let completedBytes = 0;

  async function worker() {
    while (true) {
      const offset = nextOffset;
      if (offset >= file.size) return;
      nextOffset += CHUNK_SIZE;
      const end = Math.min(file.size, offset + CHUNK_SIZE);
      const slice = file.slice(offset, end);

      const res = await fetch('/api/upload-chunk', {
        method: 'POST',
        headers: {
          'X-AirBridge-Pin': pin,
          'X-Transfer-Id': transferId,
          'X-Chunk-Offset': String(offset)
        },
        body: slice
      });
      if (!res.ok) throw new Error(`Chunk failed at ${offset}`);
      completedBytes += (end - offset);
      onProg(completedBytes);
    }
  }

  await Promise.all(Array.from({ length: CONCURRENCY }, () => worker()));

  const finRes = await fetch('/api/upload-finish', {
    method: 'POST',
    headers: {
      'X-AirBridge-Pin': pin,
      'X-Transfer-Id': transferId
    }
  });
  if (!finRes.ok) throw new Error('Finish failed');
}

function formatBytes(b) {
  if (b < 1024) return b + ' B';
  const u = ['KB','MB','GB']; let i = -1;
  do { b /= 1024; i++; } while (b >= 1024 && i < u.length - 1);
  return b.toFixed(1) + ' ' + u[i];
}
function escapeHtml(s) { return s.replace(/[&<>"']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c])); }
loadShared();
</script>
</body>
</html>
""";
}
