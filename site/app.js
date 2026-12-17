document.querySelectorAll('[data-copy]').forEach(button => {
  button.addEventListener('click', async () => {
    const label = button.textContent;
    try {
      await navigator.clipboard.writeText(button.dataset.copy);
      button.textContent = 'Copied';
    } catch {
      button.textContent = 'Select text';
    }
    setTimeout(() => button.textContent = label, 1800);
  });
});

const codecs = [
  { name: 'FIC Fast', lossless: true, color: 'fic-fast' },
  { name: 'FIC Default', lossless: true, color: 'fic-default' },
  { name: 'ImageSharp PNG', lossless: true, color: 'imagesharp' },
  { name: 'SkiaSharp PNG', lossless: true, color: 'skia' },
  { name: 'ImageSharp WebP lossless', lossless: true, color: 'imagesharp-webp' },
  { name: 'SkiaSharp WebP lossless', lossless: true, color: 'skia-webp' },
  { name: 'ImageSharp JPEG q90', lossless: false, color: 'imagesharp-jpeg' },
  { name: 'SkiaSharp JPEG q90', lossless: false, color: 'skia-jpeg' },
  { name: 'ImageSharp WebP q90', lossless: false, color: 'imagesharp-webp-lossy' },
  { name: 'SkiaSharp WebP q90', lossless: false, color: 'skia-webp-lossy' }
];
const formatBytes = bytes => bytes >= 1e9 ? `${(bytes / 1e9).toFixed(2)} GB` : `${(bytes / 1e6).toFixed(1)} MB`;

async function loadCorpusCharts() {
  const select = document.querySelector('#corpus-folder');
  if (!select) return;
  try {
    const response = await fetch('benchmark-data.json');
    if (!response.ok) throw new Error(`HTTP ${response.status}`);
    const data = await response.json();
    const folders = [...new Set(data.rows.map(row => row.folder))];
    for (const folder of folders) {
      const option = document.createElement('option');
      option.value = option.textContent = folder;
      select.append(option);
    }

    const render = () => {
      const rows = data.rows.filter(row => select.value === 'all' || row.folder === select.value);
      const groups = codecs.filter(codec => rows.some(row => row.codec === codec.name)).map(codec => rows.filter(row => row.codec === codec.name).reduce((sum, row) => ({
        ...codec,
        images: sum.images + row.images,
        pixels: sum.pixels + row.megapixels * 1e6,
        bytes: sum.bytes + row.encoded_bytes,
        encode: sum.encode + row.encode_seconds,
        decode: sum.decode + row.decode_seconds
      }), { ...codec, images: 0, pixels: 0, bytes: 0, encode: 0, decode: 0 }));
      const reference = groups[0];
      document.querySelector('#corpus-summary').textContent = `${reference.images.toLocaleString()} images · ${(reference.pixels / 1e6).toFixed(0)} megapixels`;
      for (const [metric, value, label] of [
        ['size', item => item.bytes, item => formatBytes(item.bytes)],
        ['encode', item => item.pixels / item.encode / 1e6, item => `${(item.pixels / item.encode / 1e6).toFixed(1)} MP/s`],
        ['decode', item => item.pixels / item.decode / 1e6, item => `${(item.pixels / item.decode / 1e6).toFixed(1)} MP/s`]
      ]) {
        const container = document.querySelector(`[data-chart="${metric}"]`);
        container.replaceChildren();
        const shown = metric === 'size' ? groups.filter(codec => codec.lossless) : groups;
        const max = Math.max(...shown.map(value));
        for (const item of shown) {
          const row = document.createElement('div');
          row.className = 'chart-row';
          const name = document.createElement('span');
          name.className = 'chart-label';
          name.textContent = item.name;
          const track = document.createElement('span');
          track.className = 'chart-track';
          const bar = document.createElement('span');
          bar.className = `chart-bar ${item.color}`;
          bar.style.width = `${Math.max(1, value(item) / max * 100)}%`;
          track.append(bar);
          const amount = document.createElement('span');
          amount.className = 'chart-value';
          amount.textContent = label(item);
          row.append(name, track, amount);
          container.append(row);
        }
      }
      const tbody = document.querySelector('#corpus-table-body');
      if (tbody) {
        tbody.replaceChildren();
        for (const item of groups) {
          const tr = document.createElement('tr');
          if (item.name.startsWith('FIC')) tr.className = 'highlight';
          const encMps = (item.pixels / item.encode / 1e6).toFixed(1);
          const decMps = (item.pixels / item.decode / 1e6).toFixed(1);
          const cells = [
            item.name,
            item.lossless ? formatBytes(item.bytes) : `${formatBytes(item.bytes)} (lossy)`,
            item.encode.toFixed(1),
            item.decode.toFixed(1),
            encMps,
            decMps
          ];
          for (const text of cells) {
            const td = document.createElement('td');
            td.textContent = text;
            tr.append(td);
          }
          tbody.append(tr);
        }
      }
    };
    select.addEventListener('change', render);
    render();
  } catch {
    document.querySelector('#corpus-summary').textContent = 'Benchmark charts unavailable; see the README for results.';
  }
}

function initViewTabs() {
  document.querySelectorAll('[data-tabs]').forEach(tablist => {
    const group = tablist.dataset.tabs;
    const tabs = [...tablist.querySelectorAll('[data-tab]')];
    const panels = [...document.querySelectorAll(`[data-panel^="${group}:"]`)];
    const activate = target => {
      for (const tab of tabs) tab.setAttribute('aria-selected', String(tab.dataset.tab === target));
      for (const panel of panels) panel.hidden = panel.dataset.panel !== `${group}:${target}`;
      if (group === 'synth') {
        const ctrl = document.querySelector('#synth-controls');
        if (ctrl) ctrl.hidden = target !== 'graphs';
      }
    };
    tabs.forEach(tab => tab.addEventListener('click', () => activate(tab.dataset.tab)));
  });
}

function renderBarChart(container, items, getValue, formatValue, getSublabel) {
  if (!container) return;
  container.replaceChildren();
  const max = Math.max(...items.map(getValue));
  for (const item of items) {
    const row = document.createElement('div');
    row.className = 'chart-row';
    const name = document.createElement('span');
    name.className = 'chart-label';
    name.textContent = item.label;
    const track = document.createElement('span');
    track.className = 'chart-track';
    const bar = document.createElement('span');
    bar.className = `chart-bar ${item.color}`;
    bar.style.width = `${Math.max(1, getValue(item) / max * 100)}%`;
    track.append(bar);
    const amount = document.createElement('span');
    amount.className = 'chart-value';
    amount.textContent = formatValue(item);
    if (getSublabel) {
      const sub = getSublabel(item);
      if (sub) {
        const small = document.createElement('small');
        small.textContent = sub;
        amount.append(small);
      }
    }
    row.append(name, track, amount);
    container.append(row);
  }
}

function initOuterCharts() {
  const table = document.querySelector('#outer-table');
  if (!table) return;
  const num = text => parseFloat(text.replace(/,/g, ''));
  const rows = [...table.querySelectorAll('tbody tr')].map(tr => {
    const cells = [...tr.children].map(td => td.textContent.trim());
    const [effort, codec, mb, saved, , , encMps, decMps] = cells;
    const shortCodec = codec.replace(' (built-in)', '').replace('Zstandard', 'Zstd');
    const color = codec.startsWith('rANS') ? 'strip-rans'
      : codec.startsWith('Zstandard') ? 'strip-zstd'
      : codec.startsWith('Brotli') ? 'strip-brotli'
      : 'strip-none';
    return {
      label: `${effort} · ${shortCodec}`,
      color,
      mb: num(mb),
      saved: saved === '—' ? '' : `-${saved}`,
      encMps: num(encMps),
      decMps: num(decMps)
    };
  });
  renderBarChart(document.querySelector('[data-outer-chart="size"]'), rows, r => r.mb, r => `${r.mb.toFixed(1)} MB`, r => r.saved);
  renderBarChart(document.querySelector('[data-outer-chart="encode"]'), rows, r => r.encMps, r => `${r.encMps.toFixed(1)} MP/s`);
  renderBarChart(document.querySelector('[data-outer-chart="decode"]'), rows, r => r.decMps, r => `${r.decMps.toFixed(1)} MP/s`);
}

function initSynthCharts() {
  const table = document.querySelector('#synth-table');
  const select = document.querySelector('#synth-image');
  if (!table || !select) return;
  const colorByCodec = Object.fromEntries(codecs.map(c => [c.name, c.color]));
  const num = text => parseFloat(text.replace(/[^0-9.]/g, ''));
  const allRows = [...table.querySelectorAll('tbody tr')].map(tr => {
    const [image, codec, bytes, encodeMs, decodeMs] = [...tr.children].map(td => td.textContent.trim());
    return {
      image,
      label: codec,
      color: colorByCodec[codec] || 'skia',
      bytes: num(bytes),
      encodeMs: num(encodeMs),
      decodeMs: num(decodeMs)
    };
  });
  const fmtBytes = b => b >= 1000 ? `${(b / 1000).toFixed(1)} kB` : `${b} B`;
  const render = () => {
    const items = allRows.filter(r => r.image === select.value);
    renderBarChart(document.querySelector('[data-synth-chart="size"]'), items, r => r.bytes, r => fmtBytes(r.bytes));
    renderBarChart(document.querySelector('[data-synth-chart="encode"]'), items, r => r.encodeMs, r => `${r.encodeMs.toFixed(2)} ms`);
    renderBarChart(document.querySelector('[data-synth-chart="decode"]'), items, r => r.decodeMs, r => `${r.decodeMs.toFixed(2)} ms`);
  };
  select.addEventListener('change', render);
  render();
}

initViewTabs();
loadCorpusCharts();
initOuterCharts();
initSynthCharts();

const converter = document.querySelector('#convert-form');
if (converter) {
  const input = document.querySelector('#convert-file');
  const format = document.querySelector('#output-format');
  const compression = document.querySelector('#fic-compression');
  const status = document.querySelector('#convert-status');
  const result = document.querySelector('#convert-result');
  const preview = document.querySelector('#convert-preview');
  const download = document.querySelector('#convert-download');
  const button = document.querySelector('#convert-button');
  const maxPixels = 24_000_000;
  let previewUrl, downloadUrl;
  const number = new Intl.NumberFormat('en-US');
  const size = bytes => bytes < 1000 ? `${bytes} B` : bytes < 1e6 ? `${(bytes / 1000).toFixed(2)} kB` : `${(bytes / 1e6).toFixed(2)} MB`;
  const setStat = (id, value) => { document.getElementById(id).textContent = value; };
  const isFic = async file => {
    const head = new Uint8Array(await file.slice(0, 5).arrayBuffer());
    return head.length === 5 && head[0] === 70 && head[1] === 73 && head[2] === 67 && head[3] === 0 && head[4] <= 3;
  };
  const canvasBlob = (canvas, mime, quality) => new Promise((resolve, reject) => {
    canvas.toBlob(blob => blob ? resolve(blob) : reject(new Error('The browser could not encode this image.')), mime, quality);
  });
  const imageCanvas = async file => {
    const bitmap = await createImageBitmap(file);
    try {
      if (bitmap.width * bitmap.height > maxPixels) throw new Error('This browser converter is limited to 24 million pixels.');
      const canvas = document.createElement('canvas');
      canvas.width = bitmap.width; canvas.height = bitmap.height;
      const context = canvas.getContext('2d', { willReadFrequently: true });
      if (!context) throw new Error('Canvas is unavailable.');
      context.drawImage(bitmap, 0, 0);
      return { canvas, rgba: context.getImageData(0, 0, canvas.width, canvas.height).data };
    } finally { bitmap.close(); }
  };
  const pixelsCanvas = ({ pixels, width, height, channels }) => {
    if (width * height > maxPixels) throw new Error('This browser converter is limited to 24 million pixels.');
    const canvas = document.createElement('canvas');
    canvas.width = width; canvas.height = height;
    const context = canvas.getContext('2d');
    if (!context) throw new Error('Canvas is unavailable.');
    const image = context.createImageData(width, height);
    if (channels === 4) image.data.set(pixels);
    else for (let p = 0, q = 0; p < pixels.length; p += 3, q += 4) {
      image.data[q] = pixels[p]; image.data[q + 1] = pixels[p + 1];
      image.data[q + 2] = pixels[p + 2]; image.data[q + 3] = 255;
    }
    context.putImageData(image, 0, 0);
    return canvas;
  };
  const nextFrame = () => new Promise(resolve => setTimeout(resolve, 0));

  input.addEventListener('change', async () => {
    result.hidden = true;
    const file = input.files?.[0];
    if (!file) { status.textContent = 'Choose a file to begin.'; format.disabled = true; compression.disabled = false; return; }
    const fic = await isFic(file);
    format.disabled = !fic;
    compression.disabled = fic;
    status.textContent = fic ? 'FIC detected. Choose an output format, then convert.' : 'Image detected. It will be encoded as FIC.';
  });

  converter.addEventListener('submit', async event => {
    event.preventDefault();
    const file = input.files?.[0];
    if (!file) return;
    button.disabled = true; result.hidden = true;
    status.textContent = 'Converting…';
    await nextFrame();
    const started = performance.now();
    try {
      const { encode, decode, decodeAsync } = await import('./fic.js');
      const fic = await isFic(file);
      const stem = file.name.replace(/\.[^.]*$/, '') || 'image';
      let output, outputMime, canvas, width, height, channels, ficBytes, compressionUsed;
      const compressionNames = ['None', 'Deflate', 'GZip', 'Zstandard', 'Brotli', 'rANS'];
      if (fic) {
        const source = new Uint8Array(await file.arrayBuffer());
        compressionUsed = source[4] === 1 ? (source[5] === 1 ? 'Zstandard' : 'None') :
          (source[4] === 2 || source[4] === 3) ? (compressionNames[source[5]] || 'Unknown') : 'None';
        const decoded = await decodeAsync(source);
        if (decoded.width * decoded.height > maxPixels) throw new Error('This browser converter is limited to 24 million pixels.');
        ({ width, height, channels } = decoded);
        canvas = pixelsCanvas(decoded);
        outputMime = format.value;
        if (outputMime === 'image/jpeg') {
          const flat = document.createElement('canvas');
          flat.width = width; flat.height = height;
          const context = flat.getContext('2d');
          context.fillStyle = '#fff'; context.fillRect(0, 0, width, height);
          context.drawImage(canvas, 0, 0);
          canvas = flat;
        }
        output = await canvasBlob(canvas, outputMime, outputMime === 'image/webp' ? 1 : 0.92);
        if (output.type !== outputMime) throw new Error(`${outputMime} encoding is unavailable in this browser.`);
        ficBytes = file.size;
      } else {
        if (!['image/jpeg', 'image/png', 'image/webp'].includes(file.type)) throw new Error('Choose a JPEG, PNG, WebP, or FIC file.');
        const image = await imageCanvas(file);
        width = image.canvas.width; height = image.canvas.height;
        const opaque = image.rgba.every((value, index) => (index & 3) !== 3 || value === 255);
        channels = opaque ? 3 : 4;
        let pixels = image.rgba;
        if (opaque) {
          pixels = new Uint8Array(width * height * 3);
          for (let p = 0, q = 0; p < image.rgba.length; p += 4) {
            pixels[q++] = image.rgba[p]; pixels[q++] = image.rgba[p + 1]; pixels[q++] = image.rgba[p + 2];
          }
        }
        const fileBytes = encode(pixels, width, height, channels, new Uint8Array(), compression.value);
        compressionUsed = fileBytes[4] === 2 ? compressionNames[fileBytes[5]] : 'None';
        if (compressionUsed === 'None' && compression.value !== 'None' && compression.value !== 'Auto')
          compressionUsed += ' · requested codec did not reduce size';
        const decoded = decode(fileBytes); // Confirm checksum and make the preview from the output file.
        canvas = pixelsCanvas(decoded);
        output = new Blob([fileBytes], { type: 'application/octet-stream' });
        outputMime = 'application/octet-stream';
        ficBytes = fileBytes.length;
      }
      const ext = fic ? ({ 'image/png': 'png', 'image/webp': 'webp', 'image/jpeg': 'jpg' })[outputMime] : 'fic';
      const previewBlob = fic ? output : await canvasBlob(canvas, 'image/png');
      if (previewUrl) URL.revokeObjectURL(previewUrl);
      if (downloadUrl) URL.revokeObjectURL(downloadUrl);
      previewUrl = URL.createObjectURL(previewBlob);
      downloadUrl = URL.createObjectURL(output);
      preview.src = previewUrl;
      download.href = downloadUrl;
      download.download = `${stem}.${ext}`;
      document.querySelector('#preview-caption').textContent = `${width} × ${height} preview of converted pixels`;
      document.querySelector('#result-title').textContent = `${fic ? 'FIC' : file.type.split('/')[1].toUpperCase()} → ${ext.toUpperCase()}`;
      const ratio = output.size / file.size;
      setStat('stat-dimensions', `${number.format(width)} × ${number.format(height)}`);
      setStat('stat-pixels', `${number.format(width * height * channels)} B · ${channels} channels`);
      setStat('stat-source', size(file.size));
      setStat('stat-output', size(output.size));
      setStat('stat-ratio', `${ratio.toFixed(3)}× · ${(ratio * 100).toFixed(1)}% of source`);
      setStat('stat-change', `${ratio < 1 ? ((1 - ratio) * 100).toFixed(1) + '% smaller' : ((ratio - 1) * 100).toFixed(1) + '% larger'}`);
      setStat('stat-time', `${(performance.now() - started).toFixed(0)} ms`);
      setStat('stat-bpp', `${(8 * ficBytes / (width * height)).toFixed(2)} bpp`);
      setStat('stat-compression', compressionUsed);
      status.textContent = 'Conversion complete.';
      result.hidden = false;
    } catch (error) {
      status.textContent = error instanceof Error ? error.message : 'Conversion failed.';
    } finally { button.disabled = false; }
  });
}
