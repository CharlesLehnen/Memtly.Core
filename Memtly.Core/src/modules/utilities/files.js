// Files above this size are fingerprinted from samples: reading a whole long video into memory
// is slow and can crash a phone's browser. The value is only used to spot duplicate uploads.
const FULL_HASH_LIMIT = 32 * 1024 * 1024;
const SAMPLE_SIZE = 4 * 1024 * 1024;

export async function getFileChecksum(file) {
    let source = file;
    if (file.size > FULL_HASH_LIMIT) {
        const middle = Math.floor(file.size / 2);
        source = new Blob([
            `${file.size}:`,
            file.slice(0, SAMPLE_SIZE),
            file.slice(middle, middle + SAMPLE_SIZE),
            file.slice(file.size - SAMPLE_SIZE)
        ]);
    }
    const arrayBuffer = await source.arrayBuffer();
    const hashBuffer = await crypto.subtle.digest('SHA-256', arrayBuffer);
    const hashArray = Array.from(new Uint8Array(hashBuffer));
    return hashArray.map(b => b.toString(16).padStart(2, '0')).join('');
}
