// Wedding guest experience: home screen, name prompt, Instagram-style feed and post view,
// save-to-phone, photo challenges, bingo and the leaderboards.
// Server side: Controllers/WeddingController.cs. Styles: src/css/wedding.css.

const W = {
    name: '',
    signedIn: false,
    pendingChallenge: null,   // challenge id, or { bingo: square id }, for the photo about to be picked
    ch: null,                 // the guest's challenge set, from /Wedding/Challenges
    chIndex: -1,
    bingo: null,              // the guest's current bingo card, from /Wedding/Bingo
    bingoSending: new Set(),  // squares whose photo is still uploading
    feedOpen: true,           // false until 7 AM Central on Jan 1: guests see only their own photos
    shared: null,             // the upload shown on the "your photo is saved" card
    saveCache: {}             // src -> File, so a second tap can share instantly
};

function esc(value) {
    return String(value ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
}

function isGuestPage() {
    return document.body.classList.contains('wedding-guest') && document.getElementById('wedding-home') !== null;
}

// ------------------------------------------------------------------ time

function relativeTime(iso) {
    const d = new Date(iso);
    if (isNaN(d)) return '';
    const mins = Math.round((Date.now() - d.getTime()) / 60000);
    if (mins < 1) return 'just now';
    if (mins < 60) return `${mins} min ago`;
    const hours = Math.round(mins / 60);
    if (hours < 24) return `${hours} h ago`;
    return d.toLocaleDateString(undefined, { month: 'short', day: 'numeric' });
}

function fillTimes() {
    // Only write when the text changes: the MutationObserver below would otherwise loop forever.
    document.querySelectorAll('time.wedding-caption-time').forEach(t => {
        const text = relativeTime(t.getAttribute('datetime'));
        if (t.textContent !== text) t.textContent = text;
    });
}

// ------------------------------------------------------------------ toast + sheets

function toast(message) {
    $('.w-toast').remove();
    const el = $(`<div class="w-toast" role="status">${esc(message)}</div>`).appendTo('body');
    setTimeout(() => el.addClass('show'), 10);
    setTimeout(() => { el.removeClass('show'); setTimeout(() => el.remove(), 400); }, 2600);
}

function openSheet(id, html, extraClass = '') {
    closeSheet(id);
    const el = $(`<div class="w-sheet ${extraClass}" id="${id}" role="dialog" aria-modal="true">${html}</div>`).appendTo('body');
    requestAnimationFrame(() => el.addClass('open'));
    return el;
}

function closeSheet(id) {
    $(`#${id}`).remove();
}

// ------------------------------------------------------------------ name

function hasAccount() {
    return W.name.length > 0 && W.signedIn;
}

function join(name) {
    const request = $.ajax({ url: '/Wedding/Join', method: 'POST', data: { name } }).then(res => {
        if (res && res.success) {
            W.name = res.name;
            W.signedIn = true;
            document.body.dataset.guestName = W.name;
            document.body.dataset.guestAccount = 'true';
            $('form.file-uploader-form').attr('data-identity-required', 'false');
            return res;
        }
        return $.Deferred().reject(res && res.message ? res.message : 'Please try again.');
    });
    // The upload box waits on this before sending files.
    window.weddingJoining = Promise.resolve(request).catch(() => null);
    return request;
}

// Runs action once the guest has a name and account.
// syncAction runs inside the Continue tap itself (needed to open the camera or picker on iPhone).
function withName(action, { syncAction = null } = {}) {
    if (hasAccount()) {
        if (syncAction) syncAction();
        if (action) action();
        return;
    }

    // A name from an older session but no account yet: sign in quietly.
    if (W.name.length > 0) {
        if (syncAction) syncAction();
        join(W.name).then(() => { if (action) action(); }, () => askName(action, syncAction));
        return;
    }

    askName(action, syncAction);
}

function askName(action, syncAction) {
    const sheet = openSheet('w-name', `
        <div class="w-sheet-card w-name-card">
            <img class="wedding-monogram" src="/_content/Memtly.Core/images/wedding-monogram.png" alt="" />
            <label for="w-name-input" class="w-name-label">What's your name?</label>
            <p class="w-name-hint">You'll only be asked once.</p>
            <input id="w-name-input" class="w-name-input" type="text" autocomplete="name" autocapitalize="words" maxlength="40" placeholder="Your name" value="${esc(W.name)}" />
            <p class="w-name-error" hidden></p>
            <button type="button" class="w-btn w-btn-primary w-name-go">Continue</button>
            <button type="button" class="w-btn w-btn-text w-name-cancel">Not now</button>
        </div>`, 'w-sheet-center');

    setTimeout(() => sheet.find('input').trigger('focus'), 150);

    const go = () => {
        const name = String(sheet.find('input').val() || '').trim();
        if (name.length === 0) {
            sheet.find('.w-name-error').text('Please type your name.').prop('hidden', false);
            return;
        }
        // The name is set locally at once so an upload started now is labelled correctly.
        W.name = name;
        $('form.file-uploader-form').attr('data-identity-required', 'false');
        if (syncAction) syncAction();
        closeSheet('w-name');
        join(name).then(() => { if (action) action(); }, (message) => {
            W.name = '';
            askName(action, null);
            $('#w-name .w-name-error').text(typeof message === 'string' ? message : 'Please try again.').prop('hidden', false);
            if (typeof message === 'string' && message.includes('bride and groom')) {
                $('#w-name .w-name-error').after('<a class="w-name-admin" href="/Account/Login">Jilla or Charlie? Sign in here</a>');
            }
        });
    };

    sheet.on('click', '.w-name-go', go);
    sheet.on('keydown', 'input', (e) => { if (e.key === 'Enter') { e.preventDefault(); go(); } });
    sheet.on('click', '.w-name-cancel', () => closeSheet('w-name'));
}

// ------------------------------------------------------------------ views

function showView(view, { push = true } = {}) {
    const home = $('#wedding-home');
    $('#w-challenge').remove();
    if (view !== 'mine') $('#w-mine').remove();
    if (view !== 'bingo') $('#w-bingo').remove();
    if (view === 'feed' && !W.feedOpen) view = 'home';
    if (view === 'home') {
        home.removeClass('hidden');
        home.find('.wedding-home-frame').scrollTop(0);
        loadHomeStatus();
    } else {
        home.addClass('hidden');
    }
    if (view === 'challenge') {
        openChallenges();
    }
    if (view === 'mine') {
        openMine();
    }
    if (view === 'bingo') {
        openBingo();
    }
    if (push) {
        const hash = view === 'home' ? '' : `#${view}`;
        history.replaceState(history.state, '', `${location.pathname}${location.search}${hash}`);
    }
}

function openPicker(mode) {
    if (mode === 'camera' && /Android/i.test(navigator.userAgent)) {
        // Android opens its camera for photos or for videos, never both, so ask first.
        // Shown a moment later so it lands on top of the view being opened.
        setTimeout(chooseCamera, 0);
        return;
    }
    if (typeof window.weddingOpenPicker === 'function') {
        window.weddingOpenPicker(mode);
    }
}

function chooseCamera() {
    const sheet = openSheet('w-camera', `
        <div class="w-sheet-card w-sheet-bottom">
            <button type="button" class="w-btn w-btn-primary w-btn-big" data-mode="photo"><i class="fa-solid fa-camera"></i> Take a photo</button>
            <button type="button" class="w-btn w-btn-primary w-btn-big" data-mode="video"><i class="fa-solid fa-video"></i> Record a video</button>
            <button type="button" class="w-btn w-btn-text" data-mode="cancel">Cancel</button>
        </div>`, 'w-sheet-end');
    sheet.on('click', 'button', (e) => {
        const mode = $(e.currentTarget).data('mode');
        closeSheet('w-camera');
        if (mode === 'photo' || mode === 'video') openPicker(mode);
    });
    sheet.on('click', (e) => { if (e.target === sheet[0]) closeSheet('w-camera'); });
}

function startUpload(mode) {
    W.pendingChallenge = null;   // an ordinary upload must not complete a challenge picked earlier
    // Open the picker inside the tap; the "saved" card appears once
    // a photo is chosen, on top of the shared feed (once it is open) or the home screen.
    withName(null, {
        syncAction: () => {
            openPicker(mode);
            showView(W.feedOpen ? 'feed' : 'home');
        }
    });
}

function chooseSource() {
    const sheet = openSheet('w-source', `
        <div class="w-sheet-card w-sheet-bottom">
            <button type="button" class="w-btn w-btn-primary w-btn-big" data-mode="camera"><i class="fa-solid fa-camera"></i> Take a photo or video</button>
            <button type="button" class="w-btn w-btn-primary w-btn-big" data-mode="upload"><i class="fa-solid fa-images"></i> Choose from my photos</button>
            <button type="button" class="w-btn w-btn-text" data-mode="cancel">Cancel</button>
        </div>`, 'w-sheet-end');
    sheet.on('click', 'button', (e) => {
        const mode = $(e.currentTarget).data('mode');
        closeSheet('w-source');
        if (mode === 'camera' || mode === 'upload') {
            startUpload(mode === 'camera' ? 'camera' : 'gallery');
        }
    });
    sheet.on('click', (e) => { if (e.target === sheet[0]) closeSheet('w-source'); });
}

// ------------------------------------------------------------------ likes

function setLikeUi(id, liked, count) {
    $(`.w-like[data-like="${id}"]`).toggleClass('liked', liked);
    $(`.w-post[data-post-id="${id}"] .w-likes, #w-post .w-likes`).filter(function () {
        return $(this).closest('[data-post-id]').data('post-id') == id;
    }).attr('data-count', count).text(count === 1 ? '1 like' : `${count} likes`);
}

function toggleLike(id) {
    const button = $(`.w-like[data-like="${id}"]`).first();
    const liked = button.hasClass('liked');
    const countEl = $(`[data-post-id="${id}"] .w-likes`).first();
    const before = parseInt(countEl.attr('data-count') || '0', 10);

    // Optimistic: flip at once, correct from the server reply.
    setLikeUi(id, !liked, Math.max(0, before + (liked ? -1 : 1)));
    if (!liked) {
        $(`.w-like[data-like="${id}"]`).addClass('pop');
        setTimeout(() => $(`.w-like[data-like="${id}"]`).removeClass('pop'), 350);
    }

    $.ajax({ url: '/MediaViewer/Like', method: 'POST', data: { id, action: liked ? 'unlike' : 'like' } })
        .done(res => {
            if (res && res.success) {
                setLikeUi(id, !liked, Number(res.value));
            } else {
                setLikeUi(id, liked, before);
            }
        })
        .fail(() => setLikeUi(id, liked, before));
}

// ------------------------------------------------------------------ save to phone

async function saveMedia(src, button) {
    const filename = decodeURIComponent(src.split('/').pop() || 'photo.jpg');
    const fallback = () => {
        const a = document.createElement('a');
        a.href = src;
        a.download = filename;
        document.body.appendChild(a);
        a.click();
        a.remove();
    };

    try {
        let file = W.saveCache[src];
        if (!file) {
            if (!navigator.canShare) { fallback(); return; }
            $(button).addClass('busy');
            toast('Getting it ready…');
            const blob = await (await fetch(src)).blob();
            file = new File([blob], filename, { type: blob.type || 'image/jpeg' });
            W.saveCache[src] = file;
            $(button).removeClass('busy');
        }

        if (navigator.canShare && navigator.canShare({ files: [file] })) {
            try {
                await navigator.share({ files: [file] });
            } catch (err) {
                if (err && err.name === 'NotAllowedError') {
                    // The download took too long for the phone to count it as the same tap.
                    toast('Ready! Tap save again, then "Save Image".');
                }
            }
        } else {
            fallback();
        }
    } catch {
        $(button).removeClass('busy');
        fallback();
    }
}

// ------------------------------------------------------------------ post view

function commentHtml(c) {
    return `<div class="w-comment" data-comment-id="${c.id}">
        <span class="w-avatar w-avatar-sm">${esc((c.name || '?').charAt(0).toUpperCase())}</span>
        <div class="w-comment-body"><b>${esc(c.name)}</b> ${esc(c.text)}
            <div class="w-comment-meta">${esc(relativeTime(c.time))}${c.mine ? ' · <button type="button" class="w-comment-delete">Delete</button>' : ''}</div>
        </div>
    </div>`;
}

function openPost(id, focusComment) {
    $.ajax({ url: '/Wedding/Post', method: 'GET', data: { id } }).done(post => {
        if (!post || !post.success) {
            toast('Sorry, that photo could not be opened.');
            return;
        }

        const social = post.feedOpen !== false;
        const media = post.type === 'video'
            ? `<video src="${esc(post.src)}" poster="${esc(post.thumb)}" controls playsinline preload="metadata"></video>`
            : `<img src="${esc(post.thumb)}" data-full="${esc(post.src)}" alt="Photo shared by ${esc(post.name)}" />`;

        const sheet = openSheet('w-post', `
            <div class="w-post-view" data-post-id="${post.id}">
                <div class="w-post-bar">
                    <button type="button" class="w-icon-btn w-post-close" aria-label="Back"><i class="fa-solid fa-chevron-left"></i></button>
                    <span class="w-post-bar-title">Photo</span>
                    ${post.canDelete && social ? '<button type="button" class="w-icon-btn w-post-delete" aria-label="Delete photo"><i class="fa-regular fa-trash-can"></i></button>' : '<span class="w-icon-btn"></span>'}
                </div>
                <div class="w-post-scroll">
                    <header class="w-post-head">
                        <span class="w-avatar">${esc(post.name.charAt(0).toUpperCase())}</span>
                        <span class="w-post-name">${esc(post.name)}</span>
                        <time>${esc(relativeTime(post.time))}</time>
                    </header>
                    <div class="w-post-full">${media}</div>
                    ${social ? `<div class="w-post-actions">
                        <button type="button" class="w-act w-like ${post.liked ? 'liked' : ''}" data-like="${post.id}" aria-label="Like"><i class="fa-regular fa-heart w-off"></i><i class="fa-solid fa-heart w-on"></i></button>
                        <button type="button" class="w-act w-focus-comment" aria-label="Comment"><i class="fa-regular fa-comment"></i></button>
                        <button type="button" class="w-act w-save" data-save="${esc(post.src)}" aria-label="Save to my phone"><i class="fa-solid fa-download"></i></button>
                    </div>
                    <div class="w-likes" data-count="${post.likes}">${post.likes === 1 ? '1 like' : `${post.likes} likes`}</div>
                    ${post.caption ? `<div class="w-caption"><b>${esc(post.name)}</b> ${esc(post.caption)}</div>` : ''}
                    <div class="w-comments">${post.comments.map(commentHtml).join('') || '<p class="w-no-comments">No comments yet. Be the first!</p>'}</div>` : `<div class="w-private-actions">
                        <button type="button" class="w-btn w-btn-primary w-btn-big w-save" data-save="${esc(post.src)}"><i class="fa-solid fa-download"></i> Save to my phone</button>
                        ${post.canDelete ? '<button type="button" class="w-btn w-btn-outline w-btn-big w-post-delete"><i class="fa-regular fa-trash-can"></i> Delete</button>' : ''}
                    </div>`}
                </div>
                ${social ? `<form class="w-composer" autocomplete="off">
                    <input type="text" class="w-composer-input" maxlength="2000" placeholder="Add a comment${W.name ? ` as ${esc(W.name)}` : ''}…" enterkeyhint="send" />
                    <button type="submit" class="w-composer-post" disabled>Post</button>
                </form>` : ''}
            </div>`, 'w-sheet-full');

        // Show the small preview at once, then swap in the full photo when it has loaded.
        const fullImg = sheet.find('.w-post-full img[data-full]');
        if (fullImg.length) {
            const loader = new Image();
            loader.onload = () => fullImg.attr('src', loader.src);
            loader.src = fullImg.attr('data-full');
        }

        // Pinch-zoom-free double tap to like, like Instagram
        let lastTap = 0;
        sheet.on('click', '.w-post-full img', () => {
            if (!social) return;
            const now = Date.now();
            if (now - lastTap < 350) {
                withName(() => { if (!$(`#w-post .w-like`).hasClass('liked')) toggleLike(post.id); });
            }
            lastTap = now;
        });

        sheet.on('click', '.w-post-close', () => closeSheet('w-post'));
        sheet.on('click', '.w-focus-comment', () => sheet.find('.w-composer-input').trigger('focus'));
        sheet.on('input', '.w-composer-input', (e) => {
            sheet.find('.w-composer-post').prop('disabled', String($(e.currentTarget).val()).trim().length === 0);
        });
        sheet.on('submit', '.w-composer', (e) => {
            e.preventDefault();
            const input = sheet.find('.w-composer-input');
            const value = String(input.val()).trim();
            if (!value) return;
            withName(() => postComment(post.id, value, input));
        });
        sheet.on('click', '.w-comment-delete', (e) => {
            const row = $(e.currentTarget).closest('.w-comment');
            $.ajax({ url: '/MediaViewer/DeleteComment', method: 'DELETE', data: { id: row.data('comment-id') } })
                .done(res => { if (res && res.success) { row.remove(); refreshCard(post.id); } });
        });
        sheet.on('click', '.w-post-delete', () => confirmDelete(post.id));

        if (focusComment) {
            setTimeout(() => sheet.find('.w-composer-input').trigger('focus'), 250);
        }
    }).fail(() => toast('Sorry, that photo could not be opened.'));
}

function postComment(id, value, input) {
    const button = $('#w-post .w-composer-post').prop('disabled', true);
    $.ajax({ url: '/MediaViewer/Comment', method: 'POST', data: { id, value } })
        .done(res => {
            if (res && res.success) {
                $('#w-post .w-no-comments').remove();
                $('#w-post .w-comments').append(commentHtml({ id: res.id, name: W.name, text: value, time: new Date().toISOString(), mine: true }));
                input.val('');
                const scroll = $('#w-post .w-post-scroll')[0];
                if (scroll) scroll.scrollTop = scroll.scrollHeight;
                refreshCard(id);
            } else {
                toast(res && res.message ? res.message : 'Your comment could not be posted.');
                button.prop('disabled', false);
            }
        })
        .fail(() => { toast('Your comment could not be posted.'); button.prop('disabled', false); });
}

// Refresh one feed card's comment preview after a comment changes.
function refreshCard(id) {
    $.ajax({ url: '/Wedding/Post', method: 'GET', data: { id } }).done(post => {
        if (!post || !post.success) return;
        const card = $(`.w-post[data-post-id="${id}"]`);
        const n = post.comments.length;
        const last = n > 0 ? post.comments[n - 1] : null;
        card.find('.w-top-comment').remove();
        if (last) {
            card.find('.w-view-comments').before(`<div class="w-top-comment"><b>${esc(last.name)}</b> ${esc(last.text)}</div>`);
        }
        card.find('.w-view-comments')
            .attr('data-focus-comment', n === 0 ? '1' : '0')
            .text(n === 0 ? 'Add a comment…' : n === 1 ? 'View 1 comment' : `View all ${n} comments`);
    });
}

function confirmDelete(id) {
    const sheet = openSheet('w-confirm', `
        <div class="w-sheet-card w-sheet-bottom">
            <p class="w-confirm-text">Delete this photo?</p>
            <button type="button" class="w-btn w-btn-danger w-btn-big" data-yes>Delete</button>
            <button type="button" class="w-btn w-btn-text" data-no>Keep it</button>
        </div>`, 'w-sheet-end');
    sheet.on('click', '[data-no]', () => closeSheet('w-confirm'));
    sheet.on('click', '[data-yes]', () => {
        closeSheet('w-confirm');
        $.ajax({ url: '/Wedding/DeleteMine', method: 'POST', data: { id } }).done(res => {
            if (res && res.success) {
                closeSheet('w-post');
                $(`.w-post[data-post-id="${id}"], .w-mine-item[data-post-open="${id}"]`).remove();
                if ($('#w-mine').length && $('.w-mine-item').length === 0) renderMine([]);
                toast('Deleted.');
            } else {
                toast(res && res.message ? res.message : 'It could not be deleted.');
            }
        });
    });
}

// ------------------------------------------------------------------ challenges

// Each guest has their own set of 10 (then 5 more at a time). Skipped ones stay in the set.
function loadChallenges() {
    return $.ajax({ url: '/Wedding/Challenges', method: 'GET', cache: false }).then(res => {
        if (!res || !res.success) return $.Deferred().reject();
        W.ch = res;
    });
}

function openChallenges() {
    const sheet = openSheet('w-challenge', `
        <div class="w-challenge-view">
            <div class="w-post-bar">
                <button type="button" class="w-icon-btn" data-wedding-action="home" aria-label="Home"><i class="fa-solid fa-house"></i></button>
                <span class="w-post-bar-title">Photo challenges</span>
                <button type="button" class="w-icon-btn w-open-leaderboard" aria-label="Leaderboard"><i class="fa-solid fa-ranking-star"></i></button>
            </div>
            <div class="w-challenge-body"><p class="w-challenge-loading">Loading…</p></div>
        </div>`, 'w-sheet-full w-sheet-challenge');

    sheet.on('click', '.w-open-leaderboard', () => openLeaderboard('challenges'));
    loadChallenges().then(() => renderChallenge(), () => {
        sheet.find('.w-challenge-body').html('<p class="w-challenge-loading">Sorry, the challenges could not load. Please try again.</p>');
    });
}

// The next challenge not yet done, going forward (step 1) or back (step -1) from position `from`.
function stepChallenge(from, step) {
    const items = (W.ch && W.ch.items) || [];
    for (let k = 1; k <= items.length; k++) {
        const i = ((from + step * k) % items.length + items.length) % items.length;
        if (!items[i].done) return i;
    }
    return -1;
}

function renderChallenge(index) {
    const body = $('#w-challenge .w-challenge-body');
    if (body.length === 0 || !W.ch) return;

    const ch = W.ch;
    const items = ch.items || [];
    let i = typeof index === 'number' && items[index] && !items[index].done ? index : stepChallenge(-1, 1);
    W.chIndex = i;

    const doneInSet = items.filter(x => x.done).length;
    const header = ch.badge
        ? `<p class="w-badge-line">🏅 Badge earned! ${ch.count} challenges done</p>`
        : `<p class="w-challenge-count">${ch.count} of ${ch.goal} done</p>`;
    const dots = `<div class="w-challenge-dots" role="list">${items.map((x, n) => `
        <button type="button" role="listitem" class="w-dot${x.done ? ' done' : ''}${n === i ? ' current' : ''}" data-dot="${n}"
            aria-label="Challenge ${n + 1}${x.done ? ', done' : ''}">${x.done ? '<i class="fa-solid fa-check"></i>' : n + 1}</button>`).join('')}</div>`;
    const progress = `<div class="w-challenge-progress">${header}${dots}</div>`;

    if (i < 0) {
        body.html(`${progress}
            <div class="w-challenge-card">
                <div class="w-challenge-emoji">🏆</div>
                <h2 class="w-challenge-text">You did every challenge!</h2>
                <p class="w-challenge-sub">Thank you for capturing so much of our day.</p>
            </div>
            <button type="button" class="w-btn w-btn-outline w-btn-big w-open-leaderboard">See the leaderboard</button>`);
        return;
    }

    const next = items[i];
    const others = items.filter(x => !x.done).length > 1;
    body.html(`${progress}
        <div class="w-challenge-card">
            <p class="w-challenge-kicker">Challenge ${i + 1} of ${items.length}</p>
            <div class="w-challenge-emoji">${esc(next.emoji)}</div>
            <h2 class="w-challenge-text">${esc(next.text)}</h2>
        </div>
        <button type="button" class="w-btn w-btn-primary w-btn-big" data-challenge-mode="camera"><i class="fa-solid fa-camera"></i> Take this photo</button>
        <button type="button" class="w-btn w-btn-outline w-btn-big" data-challenge-mode="gallery"><i class="fa-solid fa-images"></i> I already took it</button>
        ${others ? `<div class="w-challenge-nav">
            <button type="button" class="w-btn w-btn-text w-challenge-back"><i class="fa-solid fa-chevron-left"></i> Back</button>
            <button type="button" class="w-btn w-btn-text w-challenge-skip">Skip for now <i class="fa-solid fa-chevron-right"></i></button>
        </div>` : ''}`);

    body.off('click.challenge')
        .on('click.challenge', '[data-challenge-mode]', (e) => {
            const mode = $(e.currentTarget).data('challenge-mode');
            const id = next.id;
            withName(null, {
                syncAction: () => {
                    W.pendingChallenge = id;
                    // Challenges ask for a photo, so Android can go straight to its camera.
                    openPicker(mode === 'camera' && /Android/i.test(navigator.userAgent) ? 'photo' : mode);
                }
            });
        })
        .on('click.challenge', '.w-challenge-skip', () => renderChallenge(stepChallenge(i, 1)))
        .on('click.challenge', '.w-challenge-back', () => renderChallenge(stepChallenge(i, -1)))
        .on('click.challenge', '[data-dot]', (e) => {
            const n = parseInt($(e.currentTarget).data('dot'), 10);
            if (items[n] && !items[n].done) renderChallenge(n);
            else toast('Done! Nice one.');
        });
}

function completeChallenge(id, checksums) {
    $.ajax({ url: '/Wedding/CompleteChallenge', method: 'POST', data: { id, checksums: (checksums || []).join(',') } }).done(res => {
        if (!res || !res.success) return;
        const from = W.chIndex;
        // Uploads run in the background, so the guest may have moved on to another challenge already.
        const movedOn = W.ch && W.ch.items[from] && W.ch.items[from].id !== id && !W.ch.items[from].done;
        const sameSet = W.ch && res.state && res.state.items.length === W.ch.items.length && res.state.items[0].id === W.ch.items[0].id;
        if (res.state) W.ch = res.state;
        const nextIndex = sameSet && movedOn ? from : sameSet ? stepChallenge(typeof from === 'number' ? from : -1, 1) : undefined;

        const title = res.badgeEarned ? 'You earned your badge!' : 'Challenge complete!';
        const text = res.badgeEarned
            ? `You finished ${res.count} challenges. Keep going: there are more!`
            : res.count < W.ch.goal
                ? `${res.count} of ${W.ch.goal} done. ${W.ch.goal - res.count} more for your badge!`
                : `You've done ${res.count} challenges.`;
        const sheet = openSheet('w-done', `
            <div class="w-sheet-card w-done-card">
                <div class="w-challenge-emoji">${res.badgeEarned ? '🏅' : '🎉'}</div>
                <h2>${title}</h2>
                <p>Your photo successfully uploaded! ${text}</p>
                <button type="button" class="w-btn w-btn-primary w-btn-big" data-next>Next challenge</button>
                <button type="button" class="w-btn w-btn-outline w-btn-big" data-board>See the leaderboard</button>
            </div>`, 'w-sheet-center');
        sheet.on('click', '[data-next]', () => {
            closeSheet('w-done');
            if ($('#w-challenge').length === 0) showView('challenge'); else renderChallenge(nextIndex);
        });
        sheet.on('click', '[data-board]', () => { closeSheet('w-done'); openLeaderboard('challenges'); });
    });
}

// ------------------------------------------------------------------ bingo

function openBingo() {
    const sheet = openSheet('w-bingo', `
        <div class="w-challenge-view">
            <div class="w-post-bar">
                <button type="button" class="w-icon-btn" data-wedding-action="home" aria-label="Home"><i class="fa-solid fa-house"></i></button>
                <span class="w-post-bar-title">Photo bingo</span>
                <button type="button" class="w-icon-btn w-open-leaderboard" aria-label="Leaderboard"><i class="fa-solid fa-ranking-star"></i></button>
            </div>
            <div class="w-bingo-body"><p class="w-challenge-loading">Loading…</p></div>
        </div>`, 'w-sheet-full w-sheet-challenge');

    sheet.on('click', '.w-open-leaderboard', () => openLeaderboard('bingo'));
    sheet.on('click', '[data-square]', (e) => openSquare(parseInt($(e.currentTarget).data('square'), 10)));
    $.ajax({ url: '/Wedding/Bingo', method: 'GET', cache: false }).done(res => {
        if (!res || !res.success) return bingoError();
        W.bingo = res;
        renderBingo();
    }).fail(bingoError);
}

function bingoError() {
    $('#w-bingo .w-bingo-body').html('<p class="w-challenge-loading">Sorry, your bingo card could not load. Please try again.</p>');
}

function renderBingo() {
    const body = $('#w-bingo .w-bingo-body');
    if (body.length === 0 || !W.bingo) return;
    const b = W.bingo;
    const inRow = b.size === 3 ? 'Three' : 'Five';
    const square = (s, n) => {
        const sending = W.bingoSending.has(s.id);
        const inside = s.free
            ? `<span class="w-bingo-free">❤️</span><span class="w-bingo-text">${esc(s.text)}</span>`
            : sending
                ? '<span class="w-bingo-text">Uploading…</span>'
                : s.marked
                    ? `<img src="${esc(s.thumb)}" alt="" onerror="this.remove()" /><i class="fa-solid fa-check w-bingo-check"></i>`
                    : `<span class="w-bingo-text">${esc(s.text)}</span>`;
        return `<button type="button" class="w-bingo-sq${s.marked ? ' marked' : ''}${s.free ? ' free' : ''}${sending ? ' sending' : ''}" data-square="${n}"
            aria-label="${esc(s.text)}${s.marked && !s.free ? ', done' : ''}">${inside}</button>`;
    };
    body.html(`
        <p class="w-bingo-intro">Take a photo of…</p>
        <div class="w-bingo-grid w-bingo-${b.size}">${b.squares.map(square).join('')}</div>
        <p class="w-bingo-status">${b.lines > 0 ? `<strong>${b.lines} ${b.lines === 1 ? 'bingo' : 'bingos'}!</strong> · ` : ''}${b.count} of ${b.total} photos</p>
        <p class="w-bingo-help">${b.finished
            ? 'You filled every card. Amazing!'
            : `Tap a square to take its photo. ${inRow} in a row is BINGO!${b.hasBigger ? ' Fill the whole card to unlock a bigger one.' : ''}`}</p>`);
}

function openSquare(n) {
    const s = W.bingo && W.bingo.squares[n];
    if (!s || s.free || W.bingoSending.has(s.id)) return;
    const sheet = openSheet('w-square', `
        <div class="w-sheet-card w-square-card">
            <p class="w-challenge-kicker">Take a photo of…</p>
            <h2 class="w-square-text">${esc(s.text)}</h2>
            ${s.marked ? `<img class="w-square-photo" src="${esc(s.thumb)}" alt="Your photo" onerror="this.remove()" />` : ''}
            <button type="button" class="w-btn w-btn-primary w-btn-big" data-bingo-mode="camera"><i class="fa-solid fa-camera"></i> ${s.marked ? 'Take a new photo' : 'Take this photo'}</button>
            <button type="button" class="w-btn w-btn-outline w-btn-big" data-bingo-mode="gallery"><i class="fa-solid fa-images"></i> ${s.marked ? 'Choose a different one' : 'I already took it'}</button>
            <button type="button" class="w-btn w-btn-text" data-close>${s.marked ? 'Close' : 'Not yet'}</button>
        </div>`, 'w-sheet-center');

    sheet.on('click', '[data-close]', () => closeSheet('w-square'));
    sheet.on('click', (e) => { if (e.target === sheet[0]) closeSheet('w-square'); });
    sheet.on('click', '[data-bingo-mode]', (e) => {
        const mode = $(e.currentTarget).data('bingo-mode');
        closeSheet('w-square');
        W.pendingChallenge = { bingo: s.id };
        openPicker(mode === 'camera' && /Android/i.test(navigator.userAgent) ? 'photo' : mode);
    });
}

// The square's photo has arrived on the server: fill the square with it.
function completeBingo(id, checksum) {
    const again = () => toast('Your photo is saved, but the square could not be filled. Please try again.');
    $.ajax({ url: '/Wedding/CompleteBingo', method: 'POST', data: { id, checksum } }).done(res => {
        if (!res || !res.success) {
            if (res && res.message) toast(res.message); else again();
            return;
        }
        W.bingo = res.state;
        renderBingo();
        if (!res.newBingo && !res.cardFilled) {
            toast(`Got it! ${res.state.count} of ${res.state.total} photos.`);
            return;
        }
        const title = res.cardFilled ? 'You filled your card!' : 'BINGO!';
        const text = res.bigger
            ? 'Ready for more? You unlocked a bigger card.'
            : res.cardFilled
                ? 'That was the big one. Amazing!'
                : `That's ${res.lines} ${res.lines === 1 ? 'bingo' : 'bingos'}.${res.state.hasBigger ? ' Fill the whole card to unlock a bigger one.' : ' Keep going for more!'}`;
        const done = openSheet('w-done', `
            <div class="w-sheet-card w-done-card">
                <div class="w-challenge-emoji">${res.cardFilled ? '🏆' : '🎉'}</div>
                <h2>${title}</h2>
                <p>${text}</p>
                <button type="button" class="w-btn w-btn-primary w-btn-big" data-play>${res.bigger ? 'Play the bigger card' : res.cardFilled ? 'See my card' : 'Keep playing'}</button>
                <button type="button" class="w-btn w-btn-outline w-btn-big" data-board>See the leaderboard</button>
            </div>`, 'w-sheet-center');
        done.on('click', '[data-play]', () => {
            closeSheet('w-done');
            if ($('#w-bingo').length === 0) showView('bingo');
            else $('#w-bingo .w-bingo-body').scrollTop(0);
        });
        done.on('click', '[data-board]', () => { closeSheet('w-done'); openLeaderboard('bingo'); });
    }).fail(again);
}

// ------------------------------------------------------------------ leaderboard

function openLeaderboard(tab = 'challenges') {
    const tabs = [['challenges', 'Challenges'], ['bingo', 'Bingo'], ['photos', 'Photos']];
    const sheet = openSheet('w-board', `
        <div class="w-challenge-view">
            <div class="w-post-bar">
                <button type="button" class="w-icon-btn w-board-close" aria-label="Back"><i class="fa-solid fa-chevron-left"></i></button>
                <span class="w-post-bar-title">Leaderboard</span>
                <span class="w-icon-btn"></span>
            </div>
            <div class="w-tabs" role="tablist">${tabs.map(([id, label]) => `
                <button type="button" role="tab" class="w-tab" data-tab="${id}">${label}</button>`).join('')}</div>
            <div class="w-board-body"><p class="w-challenge-loading">Loading…</p></div>
        </div>`, 'w-sheet-full w-sheet-challenge');

    let data = null;
    const medals = ['🥇', '🥈', '🥉'];
    const list = (rows, count, empty) => rows.length === 0
        ? `<p class="w-board-empty">${empty}</p>`
        : `<ol class="w-board">${rows.map((r, i) => `
            <li class="${r.me ? 'me' : ''}">
                <span class="w-board-rank">${medals[i] || i + 1}</span>
                <span class="w-board-name">${esc(r.name)}${r.me ? ' (you)' : ''}${r.badge ? ' <span class="w-badge-pill">Badge</span>' : ''}</span>
                <span class="w-board-count">${count(r)}</span>
            </li>`).join('')}</ol>`;
    const plural = (n, one, many) => `${n} ${n === 1 ? one : many}`;

    const show = (id) => {
        tab = id;
        sheet.find('.w-tab').each(function () {
            const on = this.dataset.tab === id;
            this.classList.toggle('active', on);
            this.setAttribute('aria-selected', on ? 'true' : 'false');
        });
        if (!data) return;
        const body = sheet.find('.w-board-body');
        if (id === 'challenges') {
            body.html(`<p class="w-board-intro">Finish ${data.goal || 10} photo challenges to earn your badge.</p>
                ${list(data.challenges || [], r => plural(r.count, 'challenge', 'challenges'), 'Nobody has finished a challenge yet. Be the first!')}
                <button type="button" class="w-btn w-btn-primary w-btn-big" data-go="challenge"><i class="fa-solid fa-trophy"></i> My challenges</button>`);
        } else if (id === 'bingo') {
            body.html(`<p class="w-board-intro">Every square on your card is a photo to take.</p>
                <button type="button" class="w-btn w-btn-primary w-btn-big" data-go="bingo"><i class="fa-solid fa-table-cells"></i> My bingo card</button>
                ${list(data.bingo || [], r => plural(r.count, 'photo', 'photos') + (r.lines > 0 ? ` · ${plural(r.lines, 'bingo', 'bingos')}` : ''), 'Nobody has started bingo yet. Be the first!')}`);
        } else {
            body.html(`<p class="w-board-intro">Every photo and video counts, challenges included.</p>
                ${list(data.photos || [], r => plural(r.count, 'photo', 'photos'), 'No photos yet. Be the first!')}`);
        }
    };

    sheet.on('click', '.w-board-close', () => closeSheet('w-board'));
    sheet.on('click', '.w-tab', (e) => show(e.currentTarget.dataset.tab));
    sheet.on('click', '[data-go]', (e) => {
        const go = e.currentTarget.dataset.go;
        closeSheet('w-board');
        withName(() => showView(go));
    });
    show(tab);

    $.ajax({ url: '/Wedding/Leaderboard', method: 'GET', cache: false }).done(res => {
        data = res || {};
        show(tab);
    }).fail(() => sheet.find('.w-board-body').html('<p class="w-challenge-loading">Sorry, the leaderboard could not load. Please try again.</p>'));
}

// A small menu behind the home screen's corner icon.
function openMenu() {
    const sheet = openSheet('w-menu', `
        <div class="w-sheet-card w-sheet-bottom">
            <button type="button" class="w-btn w-btn-primary w-btn-big" data-menu="camera"><i class="fa-solid fa-camera"></i> Take a photo</button>
            <button type="button" class="w-btn w-btn-primary w-btn-big" data-menu="upload"><i class="fa-solid fa-images"></i> Upload photos</button>
            <button type="button" class="w-btn w-btn-outline w-btn-big" data-menu="mine"><i class="fa-solid fa-image"></i> My photos</button>
            <button type="button" class="w-btn w-btn-outline w-btn-big" data-menu="bingo"><i class="fa-solid fa-table-cells"></i> Photo bingo</button>
            <button type="button" class="w-btn w-btn-outline w-btn-big" data-menu="board"><i class="fa-solid fa-ranking-star"></i> Leaderboard</button>
            <button type="button" class="w-btn w-btn-text" data-menu="close">Close</button>
        </div>`, 'w-sheet-end');
    sheet.on('click', '[data-menu]', (e) => {
        const choice = $(e.currentTarget).data('menu');
        closeSheet('w-menu');
        // Camera and picker open inside this tap (iPhones require it).
        if (choice === 'camera') startUpload('camera');
        if (choice === 'upload') startUpload('gallery');
        if (choice === 'mine') withName(() => showView('mine'));
        if (choice === 'bingo') withName(() => showView('bingo'));
        if (choice === 'board') openLeaderboard();
    });
    sheet.on('click', (e) => { if (e.target === sheet[0]) closeSheet('w-menu'); });
}

// ------------------------------------------------------------------ "your photo is saved" card

// Shown the moment a photo is taken or picked, and turns into a big check mark once it has arrived.
// Guests otherwise could not tell it was sent, and went looking for it to upload it again.
function openShared({ id, files }) {
    closeShared();
    const video = files.every(f => f.type.startsWith('video/'));
    W.shared = {
        id,
        n: files.length,
        thing: files.some(f => f.type.startsWith('video/')) && !video ? 'file' : video ? 'video' : 'photo',
        url: URL.createObjectURL(files[0])
    };
    const media = files[0].type.startsWith('video/')
        ? `<video src="${W.shared.url}#t=0.1" muted playsinline preload="metadata"></video>`
        : `<img src="${W.shared.url}" alt="" onerror="this.remove()" />`;
    const sheet = openSheet('w-shared', `
        <div class="w-shared-body">
            <div class="w-shared-photo">${media}<span class="w-shared-mark" aria-hidden="true"></span></div>
            <div role="status"><h2></h2><p></p></div>
            <button type="button" class="w-btn w-btn-primary w-btn-big" data-shared="retry" hidden>Try again</button>
            <button type="button" class="w-btn w-btn-primary w-btn-big w-shared-more" data-shared="more"></button>
            <button type="button" class="w-btn w-btn-outline" data-shared="done"></button>
        </div>`, 'w-sheet-full');
    sheet.find('[data-shared="more"]').html(W.feedOpen
        ? '<i class="fa-solid fa-heart"></i> See everyone\'s photos'
        : '<i class="fa-solid fa-camera"></i> Take another photo');
    sheet.find('[data-shared="done"]').text(W.feedOpen ? 'Add more photos' : 'I\'m done for now');
    document.body.classList.add('w-shared-open');

    sheet.on('click', '[data-shared]', (e) => {
        const choice = $(e.currentTarget).data('shared');
        if (choice === 'retry') {
            setShared('sending');
            window.weddingRetryUploads();
        } else if (choice === 'more' && !W.feedOpen) {
            W.pendingChallenge = null;
            // The card stays underneath, in case the camera is closed without a photo.
            openPicker(/Android/i.test(navigator.userAgent) ? 'photo' : 'camera');
        } else if (choice === 'done' && W.feedOpen) {
            W.pendingChallenge = null;
            openPicker('gallery');
        } else {
            closeShared();
            showView(W.feedOpen ? 'feed' : 'home');
        }
    });
    setShared('sending');
}

function closeShared() {
    if (W.shared) URL.revokeObjectURL(W.shared.url);
    W.shared = null;
    closeSheet('w-shared');
    document.body.classList.remove('w-shared-open');
}

function setShared(state, detail = {}) {
    const sheet = $('#w-shared');
    if (!W.shared || sheet.length === 0) return;
    const { n, thing } = W.shared;
    const what = n === 1 ? `Your ${thing}` : `Your ${n} ${thing}s`;
    const [title, text] = {
        sending: [`Sending ${what.toLowerCase()}…`, 'Please keep this page open.'],
        saved: [`${what} successfully uploaded!`, ''],
        duplicate: [n === 1 ? `We already have this ${thing}!` : 'We already have these!', 'It was uploaded earlier. You don\'t need to send it again.'],
        failed: [detail.failed < n ? `${detail.failed} of ${n} didn't go through` : `${what} didn't go through`, 'Check your signal, then tap Try again.']
    }[state];
    sheet.attr('data-state', state);
    sheet.find('h2').text(title);
    sheet.find('[role="status"] p').html(text);
    sheet.find('.w-shared-mark').html(state === 'sending' ? '…' : state === 'failed' ? '!' : '<i class="fa-solid fa-check"></i>');
    sheet.find('[data-shared="retry"]').prop('hidden', state !== 'failed');
    sheet.find('[data-shared="more"]').toggleClass('w-btn-outline', state === 'failed').toggleClass('w-btn-primary', state !== 'failed');
}

// ------------------------------------------------------------------ "3 photos saved" on the home screen

function loadHomeStatus() {
    const el = $('#w-home-status');
    if (el.length === 0) return;
    if (!hasAccount()) { el.prop('hidden', true); return; }
    $.ajax({ url: '/Wedding/Mine', method: 'GET', cache: false }).done(res => {
        const items = (res && res.items) || [];
        if (items.length === 0) { el.prop('hidden', true); return; }
        const videos = items.filter(i => i.type === 'video').length;
        const things = (videos === 0 ? 'photo' : videos === items.length ? 'video' : 'photos and video') + (items.length === 1 ? '' : 's');
        el.html(`<span class="w-home-thumbs">${items.slice(0, 3).map(i => `<img src="${esc(i.thumb)}" alt="" onerror="this.remove()" />`).join('')}</span>
            <span class="w-home-saved"><strong><i class="fa-solid fa-check"></i> ${items.length} ${things} uploaded</strong>
            <span>Thank you! Tap to see.</span></span>`).prop('hidden', false);
    });
}

// Back after a while (phone was locked or put away): start again from the big camera button.
// Challenges and bingo stay open, since guests take photos from there too.
function watchReturn() {
    let hiddenAt = 0;
    document.addEventListener('visibilitychange', () => {
        if (document.hidden) { hiddenAt = Date.now(); return; }
        const away = hiddenAt ? Date.now() - hiddenAt : 0;
        if (away < 3 * 60000 || W.feedOpen || $('#w-challenge, #w-bingo, #w-name').length > 0) return;
        if (window.weddingIsUploading && window.weddingIsUploading()) return;
        if ($('#w-shared').attr('data-state') === 'failed') return;
        closeShared();
        ['w-menu', 'w-camera', 'w-post', 'w-confirm', 'w-done', 'w-board'].forEach(closeSheet);
        showView('home');
    });
}

// ------------------------------------------------------------------ my photos (before the feed opens)

function openMine() {
    const sheet = openSheet('w-mine', `
        <div class="w-challenge-view">
            <div class="w-post-bar">
                <button type="button" class="w-icon-btn" data-wedding-action="home" aria-label="Home"><i class="fa-solid fa-house"></i></button>
                <span class="w-post-bar-title">My photos</span>
                <span class="w-icon-btn"></span>
            </div>
            <div class="w-mine-body"><p class="w-challenge-loading">Loading…</p></div>
        </div>`, 'w-sheet-full w-sheet-challenge');
    sheet.on('click', '.w-mine-add', (e) => startUpload($(e.currentTarget).data('mode')));
    loadMine();
}

function loadMine() {
    if (!hasAccount()) {
        renderMine([]);
        return;
    }
    $.ajax({ url: '/Wedding/Mine', method: 'GET', cache: false })
        .done(res => renderMine((res && res.items) || []))
        .fail(() => $('#w-mine .w-mine-body').html('<p class="w-challenge-loading">Sorry, your photos could not load. Please try again.</p>'));
}

function renderMine(items) {
    const body = $('#w-mine .w-mine-body');
    if (body.length === 0) return;
    const add = `<div class="w-mine-actions">
            <button type="button" class="w-btn w-btn-primary w-mine-add" data-mode="camera"><i class="fa-solid fa-camera"></i> Take a photo</button>
            <button type="button" class="w-btn w-btn-outline w-mine-add" data-mode="gallery"><i class="fa-solid fa-images"></i> Add from phone</button>
        </div>`;
    if (items.length === 0) {
        body.html(`<p class="w-mine-empty">Photos and videos you share will show up here.</p>${add}`);
        return;
    }
    body.html(`<p class="w-mine-note">Only you can see these for now.<br />Everyone's photos will be shared on January 1.</p>
        <div class="w-mine-grid">${items.map(it => `
            <button type="button" class="w-mine-item" data-post-open="${it.id}" aria-label="Open">
                <img src="${esc(it.thumb)}" alt="" loading="lazy" />
                ${it.type === 'video' ? '<span class="w-mine-play"><i class="fa-solid fa-play"></i></span>' : ''}
            </button>`).join('')}</div>${add}`);
}

// ------------------------------------------------------------------ wiring

function bind() {
    $(document).on('click', '[data-wedding-action]', (e) => {
        e.preventDefault();
        const action = $(e.currentTarget).data('wedding-action');
        switch (action) {
            case 'camera':
                startUpload('camera');
                break;
            case 'upload':
                startUpload('gallery');
                break;
            case 'feed':
                showView('feed');
                break;
            case 'mine':
                withName(() => showView('mine'));
                break;
            case 'leaderboard':
                openLeaderboard();
                break;
            case 'bingo':
                closeSheet('w-board');
                withName(() => showView('bingo'));
                break;
            case 'menu':
                openMenu();
                break;
            case 'challenge':
                closeSheet('w-board');
                withName(() => showView('challenge'));
                break;
            case 'home':
                closeSheet('w-board');
                showView('home');
                break;
        }
    });

    $(document).on('click', '.w-like', (e) => {
        e.preventDefault();
        const id = $(e.currentTarget).data('like');
        withName(() => toggleLike(id));
    });

    $(document).on('click', '[data-post-open]', (e) => {
        e.preventDefault();
        openPost($(e.currentTarget).data('post-open'), String($(e.currentTarget).data('focus-comment')) === '1');
    });

    $(document).on('click', '[data-save]', (e) => {
        e.preventDefault();
        saveMedia($(e.currentTarget).data('save'), e.currentTarget);
    });

    document.addEventListener('wedding:sending', (e) => {
        if (!e.detail.challenge) openShared(e.detail);
        else if (!e.detail.challenge.bingo) toast('Got it! Sending your photo…');
    });

    document.addEventListener('wedding:progress', (e) => {
        if ($('#w-shared').attr('data-state') === 'sending') $('#w-shared .w-shared-mark').text(`${e.detail.percent}%`);
    });

    document.addEventListener('wedding:uploaded', (e) => {
        const count = e.detail && e.detail.count ? e.detail.count : 0;
        const duplicates = e.detail && e.detail.duplicates ? e.detail.duplicates : 0;
        const square = e.detail && e.detail.challenge && e.detail.challenge.bingo;
        if (square) {
            W.bingoSending.delete(square);
            renderBingo();
            // A photo the guest had already uploaded counts too, so duplicates are fine here.
            if (e.detail.checksum) completeBingo(square, e.detail.checksum);
        } else if (count > 0 && e.detail.challenge) {
            completeChallenge(e.detail.challenge, e.detail.checksums);
        } else if (W.shared && W.shared.id === e.detail.id) {
            setShared(e.detail.failed > 0 ? 'failed' : count > 0 ? 'saved' : 'duplicate', e.detail);
        } else if (count === 0 && duplicates > 0) {
            toast(duplicates === 1 ? 'That photo was already uploaded.' : 'Those photos were already uploaded.');
        } else if (count > 0) {
            toast(W.feedOpen
                ? (count === 1 ? 'Thank you! Your photo is up.' : `Thank you! ${count} photos are up.`)
                : (count === 1 ? 'Thank you! Your photo is saved.' : `Thank you! ${count} photos are saved.`));
        }
        if ($('#w-mine').length) loadMine();
        loadHomeStatus();
    });

    // New posts arrive by scroll loading; give them times too.
    let timesQueued = false;
    new MutationObserver(() => {
        if (timesQueued) return;
        timesQueued = true;
        requestAnimationFrame(() => { timesQueued = false; fillTimes(); });
    }).observe(document.getElementById('main-wrapper') || document.body, { childList: true, subtree: true });

    window.addEventListener('hashchange', () => route(false));
}

// Reload when the shared feed opens, so open phones switch over at 7 AM by themselves.
function scheduleOpening(seconds) {
    if (W.feedOpen || !(seconds > 0) || seconds > 3 * 24 * 3600) return;
    const at = Date.now() + seconds * 1000 + 5000;
    const check = () => {
        if (Date.now() < at) return;
        // Never cut off an upload; look again shortly.
        if (window.weddingIsUploading && window.weddingIsUploading()) setTimeout(check, 10000);
        else location.reload();
    };
    setTimeout(check, seconds * 1000 + 5000);
    // Phones pause timers in the background; check again when the page comes back.
    document.addEventListener('visibilitychange', () => { if (!document.hidden) check(); });
}

function route(push) {
    const hash = location.hash.replace('#', '');
    if (hash === 'feed') {
        showView('feed', { push });
    } else if (hash === 'mine' && hasAccount()) {
        showView('mine', { push });
    } else if (hash === 'bingo' && hasAccount()) {
        showView('bingo', { push });
    } else if (hash === 'challenge' && hasAccount()) {
        showView('challenge', { push });
    } else {
        showView('home', { push });
    }
}

function init() {
    fillTimes();
    if (!isGuestPage()) return;

    W.name = document.body.dataset.guestName || '';
    const home = document.getElementById('wedding-home');
    W.feedOpen = home.dataset.feedOpen !== 'false';
    scheduleOpening(parseInt(home.dataset.opensIn || '0', 10));
    W.signedIn = document.body.dataset.guestAccount === 'true';
    if (W.name) {
        $('form.file-uploader-form').attr('data-identity-required', 'false');
    }

    window.weddingHandlesUploads = true;
    window.weddingTakeChallenge = () => {
        const id = W.pendingChallenge;
        W.pendingChallenge = null;
        if (id && id.bingo) {
            W.bingoSending.add(id.bingo);
            renderBingo();
        }
        return id;
    };
    window.weddingChooseSource = chooseSource;

    bind();
    watchReturn();
    route(false);
}

export default init;
