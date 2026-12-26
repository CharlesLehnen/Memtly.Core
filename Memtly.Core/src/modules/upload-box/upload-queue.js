// Wedding: sends photos and videos in the background, several at a time, with retries.
// Shows a slim bar at the bottom of the screen so guests can keep using the app meanwhile.
import { getFileChecksum } from '@utilities/files';

const CHUNK_SIZE = 10 * 1024 * 1024;
const MAX_FILES = 3;            // files in progress at once
const MAX_REQUESTS = 4;         // requests in flight at once, leaving room for the rest of the app
const RETRY_DELAYS = [2000, 4000, 8000, 15000, 30000];
const STALL_MS = 45000;         // no bytes sent for this long: drop the request and retry

let waiting = [];
let running = 0;
let requests = 0;
let requestQueue = [];
let jobs = [];                  // everything in the current run, for the progress bar
let wakeLock = null;

const wait = (ms) => new Promise(resolve => setTimeout(resolve, ms));

export function isUploading() {
    return waiting.length > 0 || running > 0;
}

function waitForConnection(ms) {
    if (navigator.onLine !== false) return wait(ms);
    return new Promise(resolve => {
        const done = () => { clearTimeout(timer); window.removeEventListener('online', done); resolve(); };
        const timer = setTimeout(done, 30000);
        window.addEventListener('online', done);
    });
}

async function withRequestSlot(work) {
    if (requests >= MAX_REQUESTS) {
        await new Promise(resolve => requestQueue.push(resolve));
    } else {
        requests++;
    }
    try {
        return await work();
    } finally {
        const next = requestQueue.shift();
        if (next) next(); else requests--;
    }
}

function post(job, index, total) {
    const start = index * CHUNK_SIZE;
    const chunk = job.file.slice(start, Math.min(start + CHUNK_SIZE, job.file.size));
    const data = new FormData();
    data.append('__RequestVerificationToken', job.batch.token);
    data.append('RequestId', job.batch.requestId);
    data.append('UploadId', job.uploadId);
    data.append('CollectionId', job.batch.collectionId);
    data.append('GalleryId', job.batch.galleryId);
    data.append('SecretKey', job.batch.secretKey ?? '');
    data.append('File', chunk, job.file.name);
    data.append('FileSize', job.file.size);
    data.append('FileChecksum', job.checksum);
    data.append('ChunkIndex', index);
    data.append('TotalChunks', total);

    return new Promise((resolve, reject) => {
        const xhr = new XMLHttpRequest();
        let stall = null;
        const watch = () => { clearTimeout(stall); stall = setTimeout(() => xhr.abort(), STALL_MS); };
        const lost = () => { clearTimeout(stall); job.sent[index] = 0; drawBar(); reject({ retry: true }); };

        xhr.upload.addEventListener('progress', (e) => {
            watch();
            job.sent[index] = Math.min(e.loaded, chunk.size);
            drawBar();
        });
        // Everything is sent; the server may still need a while to join and check a long video.
        xhr.upload.addEventListener('load', () => clearTimeout(stall));
        xhr.addEventListener('error', lost);
        xhr.addEventListener('abort', lost);
        xhr.addEventListener('load', () => {
            clearTimeout(stall);
            let body = null;
            try { body = JSON.parse(xhr.responseText); } catch { }
            if (xhr.status === 200 && body?.success === true) {
                job.sent[index] = chunk.size;
                drawBar();
                resolve(body);
            } else if (body?.errors?.length > 0) {
                reject({ retry: false, message: [].concat(body.errors).join(' ') });
            } else {
                job.sent[index] = 0;
                reject({ retry: xhr.status >= 500 || xhr.status === 429 || xhr.status === 408 || xhr.status === 0 });
            }
        });
        xhr.open('POST', '/Gallery/UploadFileChunk');
        xhr.setRequestHeader('X-Requested-With', 'XMLHttpRequest');
        watch();
        xhr.send(data);
    });
}

async function sendChunk(job, index, total) {
    for (let attempt = 0; ; attempt++) {
        try {
            return await withRequestSlot(() => post(job, index, total));
        } catch (error) {
            // The first try got through but its answer was lost: the server already has the file.
            if (attempt > 0 && isDuplicate(error)) return { success: true, complete: true };
            if (!error?.retry || attempt >= RETRY_DELAYS.length) throw error;
            await waitForConnection(RETRY_DELAYS[attempt]);
        }
    }
}

function isDuplicate(error) {
    return /duplicate/i.test(error?.message ?? '');
}

async function sendFile(job) {
    job.checksum = job.checksum || await getFileChecksum(job.file);
    const total = Math.max(1, Math.ceil(job.file.size / CHUNK_SIZE));

    // The server joins the pieces when it has them all, so the last piece goes alone, after the others.
    let next = 0;
    let failure = null;
    const worker = async () => {
        while (next < total - 1 && !failure) {
            const index = next++;
            try { await sendChunk(job, index, total); } catch (error) { failure = failure || error || {}; }
        }
    };
    await Promise.all(Array.from({ length: Math.min(MAX_REQUESTS, total - 1) }, worker));
    if (failure) throw failure;

    await sendChunk(job, total - 1, total);
}

function pump() {
    while (running < MAX_FILES && waiting.length > 0) {
        const job = waiting.shift();
        running++;
        job.state = 'sending';
        sendFile(job)
            .then(() => { job.state = 'done'; job.batch.uploaded++; })
            .catch((error) => {
                console.error('Upload failed', job.file.name, error);
                job.state = isDuplicate(error) ? 'duplicate' : 'failed';
                job.message = error?.message ?? '';
            })
            .then(() => {
                running--;
                job.batch.left--;
                if (job.batch.left === 0) finishBatch(job.batch);
                pump();
                if (!isUploading()) finishRun();
                drawBar();
            });
    }
}

function finishBatch(batch) {
    const count = batch.uploaded;
    batch.uploaded = 0;
    const first = batch.jobs.find(j => j.state === 'done') || batch.jobs.find(j => j.state === 'duplicate');
    batch.onFinished({
        id: batch.requestId,
        failed: batch.jobs.filter(j => j.state === 'failed').length,
        count,
        duplicates: batch.jobs.filter(j => j.state === 'duplicate').length,
        checksum: first ? first.checksum : null,
        checksums: batch.jobs.filter(j => j.state === 'done').map(j => j.checksum)
    });
}

function finishRun() {
    releaseWakeLock();
    if (!jobs.some(j => j.state === 'failed')) jobs = [];
}

export function enqueue(files, batch) {
    batch.uploaded = 0;
    batch.left = files.length;
    batch.requestId = crypto.randomUUID();
    batch.jobs = files.map(file => ({ file, batch, uploadId: crypto.randomUUID(), sent: [], state: 'waiting' }));
    jobs.push(...batch.jobs);
    waiting.push(...batch.jobs);
    requestWakeLock();
    drawBar();
    pump();
    return batch.requestId;
}

function retryFailed() {
    const failed = jobs.filter(j => j.state === 'failed');
    jobs = jobs.filter(j => j.state !== 'done' && j.state !== 'duplicate');
    failed.forEach(job => {
        job.state = 'waiting';
        job.sent = [];
        job.uploadId = crypto.randomUUID();
        job.batch.left++;
        waiting.push(job);
    });
    requestWakeLock();
    drawBar();
    pump();
}

// ---- progress bar

function drawBar() {
    let bar = document.getElementById('w-upload-bar');
    const failed = jobs.filter(j => j.state === 'failed');
    const active = isUploading();

    document.body.classList.toggle('w-uploading', active || failed.length > 0);
    if (!active && failed.length === 0) {
        bar?.remove();
        return;
    }

    if (!bar) {
        bar = document.createElement('div');
        bar.id = 'w-upload-bar';
        bar.innerHTML = `<div class="w-upload-fill"></div>
            <div class="w-upload-text" role="status"><strong></strong><span></span></div>
            <button type="button" class="w-upload-retry">Try again</button>
            <button type="button" class="w-upload-close" aria-label="Close">&times;</button>`;
        bar.querySelector('.w-upload-retry').addEventListener('click', retryFailed);
        bar.querySelector('.w-upload-close').addEventListener('click', () => { jobs = []; drawBar(); });
        document.body.appendChild(bar);
    }

    const title = bar.querySelector('strong');
    const note = bar.querySelector('span');
    const setText = (el, text) => { if (el.textContent !== text) el.textContent = text; };
    bar.classList.toggle('failed', !active);

    if (!active) {
        setText(title, failed.length === 1 ? "1 didn't upload" : `${failed.length} didn't upload`);
        setText(note, failed.find(j => j.message)?.message || 'Check your connection.');
        return;
    }

    const size = jobs.reduce((sum, j) => sum + j.file.size, 0);
    const sent = jobs.reduce((sum, j) => sum + (j.state === 'sending' || j.state === 'waiting'
        ? j.sent.reduce((a, n) => a + (n || 0), 0) : j.file.size), 0);
    const percent = size > 0 ? Math.min(100, Math.floor(sent / size * 100)) : 0;
    const finished = jobs.filter(j => j.state !== 'sending' && j.state !== 'waiting').length;
    bar.querySelector('.w-upload-fill').style.width = `${percent}%`;
    setText(title, percent >= 100 ? 'Almost done…'
        : jobs.length === 1 ? `Uploading… ${percent}%`
            : `Uploading ${Math.min(finished + 1, jobs.length)} of ${jobs.length} · ${percent}%`);
    setText(note, 'Keep this page open');
    document.dispatchEvent(new CustomEvent('wedding:progress', { detail: { percent } }));
}

// ---- keep the phone awake and warn before leaving

async function requestWakeLock() {
    try {
        if (!wakeLock && 'wakeLock' in navigator) {
            wakeLock = await navigator.wakeLock.request('screen');
            wakeLock.addEventListener('release', () => { wakeLock = null; });
            if (!isUploading()) releaseWakeLock();
        }
    } catch { }
}

function releaseWakeLock() {
    wakeLock?.release().catch(() => { });
    wakeLock = null;
}

document.addEventListener('visibilitychange', () => {
    if (!document.hidden && isUploading()) requestWakeLock();
});

window.addEventListener('beforeunload', (e) => {
    if (isUploading()) {
        e.preventDefault();
        e.returnValue = '';
    }
});

window.weddingIsUploading = isUploading;
window.weddingRetryUploads = retryFailed;
