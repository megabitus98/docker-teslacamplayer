function getProperty(object, property) {
    return object[property];
}

function matchesMedia(query) {
    return window.matchMedia(query).matches;
}

// Fullscreen ESC key handling for grid tiles
let __escHandler = null;
function registerEscHandler(dotNetRef) {
    unregisterEscHandler();
    __escHandler = function (e) {
        // Not when it closes a dialog on top of the video
        if (e && (e.key === 'Escape' || e.key === 'Esc') && !document.querySelector('.mud-dialog-container')) {
            try { dotNetRef.invokeMethodAsync('ExitFullscreenFromJs'); } catch { }
        }
    };
    document.addEventListener('keydown', __escHandler, { passive: true, capture: true }); // while the dialog is still there
}

function unregisterEscHandler() {
    if (__escHandler) {
        document.removeEventListener('keydown', __escHandler, true);
        __escHandler = null;
    }
}

// MudBlazor hears Esc only while the focus is in the dialog. It is on the page after a click on the title, and when
// the button that was pressed disappears (Cancel Export, Delete).
document.addEventListener('keydown', e => {
    if (e.key === 'Escape' && document.activeElement === document.body) {
        [...document.querySelectorAll('.mud-dialog')].pop()?.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', code: 'Escape' }));
    }
});

// The keyboard of a phone lies over the page and changes neither 100dvh nor position: fixed. Dialogs fill what it leaves, see _dialogs.scss.
window.visualViewport?.addEventListener('resize', fitDialogs);
window.visualViewport?.addEventListener('scroll', fitDialogs);
function fitDialogs(event) {
    const { offsetTop, height, scale } = window.visualViewport;
    const root = document.documentElement;
    const isCovered = scale === 1 && root.clientHeight - height > 100;
    if (!isCovered && !root.style.getPropertyValue('--visible-height')) return;

    root.style.setProperty('--visible-top', isCovered ? `${offsetTop}px` : '');
    root.style.setProperty('--visible-height', isCovered ? `${height}px` : '');
    if (isCovered && event.type === 'resize' && document.activeElement?.closest('.mud-dialog-content')) document.activeElement.scrollIntoView({ block: 'center' });
}

// An export opened in a new tab: when its player is closed, Safari on the iPhone loads this page again, without the open event.
document.addEventListener('click', event => {
    const link = event.target.closest?.('.watch-export');
    if (!link || !HTMLVideoElement.prototype.webkitSetPresentationMode || !matchesMedia('(pointer: coarse)')) return; // only Safari has it
    event.preventDefault();
    const video = document.createElement('video');
    video.src = link.href;
    video.addEventListener('loadedmetadata', () => video.webkitEnterFullscreen());
    for (const end of ['webkitendfullscreen', 'error']) video.addEventListener(end, () => video.remove());
    document.body.append(video);
    video.play();
});

function prefersReducedMotion() {
    return window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
}

window.clipViewer = window.clipViewer || {};

window.clipViewer.captureTileRect = function (tileEl) {
    if (!tileEl) {
        return null;
    }

    const rect = tileEl.getBoundingClientRect();
    return [rect.left, rect.top, rect.width, rect.height];
};

function playFlipAnimation(tileEl, fromRect, toRect, options) {
    if (!tileEl || !fromRect || !toRect) {
        return false;
    }

    if (!toRect.width || !toRect.height) {
        return false;
    }

    const removePendingClass = !!(options && options.removePendingClass);

    const translateX = fromRect.left - toRect.left;
    const translateY = fromRect.top - toRect.top;
    const scaleX = fromRect.width / toRect.width;
    const scaleY = fromRect.height / toRect.height;

    tileEl.style.transformOrigin = 'top left';
    tileEl.style.willChange = 'transform';
    tileEl.style.transition = 'none';
    tileEl.style.transform = `translate(${translateX}px, ${translateY}px) scale(${scaleX}, ${scaleY})`;
    tileEl.style.zIndex = '20';
    tileEl.style.pointerEvents = 'none';
    // The scale transform would blow the label text up mid-flight; hide it and fade back at the end.
    tileEl.classList.add('is-flip-animating');

    if (removePendingClass && tileEl.classList.contains('is-transition-pending')) {
        tileEl.classList.remove('is-transition-pending');
        tileEl.style.opacity = '1';
        tileEl.style.visibility = 'visible';
    }

    // Force layout so the initial transform is committed before animating.
    tileEl.getBoundingClientRect();

    return new Promise(resolve => {
        const finish = () => {
            tileEl.style.transition = '';
            tileEl.style.transform = '';
            tileEl.style.willChange = '';
            tileEl.style.zIndex = '';
            tileEl.style.pointerEvents = '';
            tileEl.style.opacity = '';
            tileEl.style.visibility = '';
            tileEl.classList.remove('is-transition-pending');
            tileEl.classList.remove('is-flip-animating');
            tileEl.removeEventListener('transitionend', onEnd);
            resolve(true);
        };

        const onEnd = (event) => {
            if (!event || event.propertyName === 'transform') {
                finish();
            }
        };

        requestAnimationFrame(() => {
            tileEl.style.transition = 'transform 300ms cubic-bezier(0.22, 1, 0.36, 1)';
            tileEl.style.transform = 'translate(0px, 0px) scale(1, 1)';
        });

        tileEl.addEventListener('transitionend', onEnd, { once: true });

        setTimeout(finish, 400);
    });
}

window.clipViewer.animateFullscreenEnter = async function (gridEl, tileEl, startRectArray) {
    if (!gridEl || !tileEl || prefersReducedMotion()) {
        return false;
    }

    const alreadyFullscreen = tileEl.classList.contains('is-fullscreen');
    if (!alreadyFullscreen) {
        return false;
    }

    let startRect;

    if (Array.isArray(startRectArray) && startRectArray.length === 4) {
        startRect = {
            left: startRectArray[0],
            top: startRectArray[1],
            width: startRectArray[2],
            height: startRectArray[3]
        };
    } else {
        startRect = tileEl.getBoundingClientRect();
    }

    const endRect = tileEl.getBoundingClientRect();

    return await playFlipAnimation(tileEl, startRect, endRect, { removePendingClass: true });
};

window.clipViewer.animateFullscreenExit = async function (gridEl, tileEl) {
    if (!gridEl || !tileEl || prefersReducedMotion()) {
        return false;
    }

    const isFullscreen = tileEl.classList.contains('is-fullscreen');
    if (!isFullscreen) {
        return false;
    }

    const startRect = tileEl.getBoundingClientRect();

    tileEl.classList.remove('is-fullscreen');
    gridEl.classList.remove('fullscreen-active');

    const endRect = tileEl.getBoundingClientRect();

    return await playFlipAnimation(tileEl, startRect, endRect, { removePendingClass: true });
};

// Helper function for getting element bounding rect
function getElementBoundingRect(element) {
    if (!element) {
        return null;
    }
    const rect = element.getBoundingClientRect();
    return {
        left: rect.left,
        top: rect.top,
        width: rect.width,
        height: rect.height
    };
}

// iOS moves a range only with a finger that hits its small knob, and takes a swipe that starts near the edge of the
// screen for "back". Here the timeline follows a finger that touches it anywhere.
window.clipViewer.followTouch = function (timeline) {
    const follow = event => {
        event.preventDefault();
        const slider = event.target;
        if (slider.type !== "range") {
            return; // an export marker
        }
        const { left, width } = timeline.getBoundingClientRect();
        slider.value = slider.max * (event.targetTouches[0].clientX - left) / width;
        slider.dispatchEvent(new Event("input", { bubbles: true }));
    };
    timeline.addEventListener("touchstart", follow, { passive: false });
    timeline.addEventListener("touchmove", follow, { passive: false });
};

// Helper to fetch video as ArrayBuffer for SEI parsing
async function fetchVideoAsArrayBuffer(videoUrl) {
    const response = await fetch(videoUrl);
    return await response.arrayBuffer();
}

// Keep tile labels inside the letterboxed video frame: object-fit:contain leaves
// bars around the video, so compute the rendered video rect per tile and expose
// it as CSS insets the label overlay aligns to.
window.clipViewer.observeVideoFraming = function (gridEl) {
    if (!gridEl) {
        return;
    }

    const update = () => {
        for (const tile of gridEl.querySelectorAll(".grid-tile")) {
            const video = tile.querySelector("video");
            const label = tile.querySelector(".tile-label");
            if (!label || !video || !video.videoWidth || !video.videoHeight) {
                continue;
            }
            // The layout for a phone gives the tiles the shape of the video
            gridEl.parentElement.style.setProperty("--video-ratio", (video.videoWidth / video.videoHeight).toFixed(4));
            const tw = tile.clientWidth;
            const th = tile.clientHeight;
            const scale = Math.min(tw / video.videoWidth, th / video.videoHeight);
            const insetX = Math.max(0, (tw - video.videoWidth * scale) / 2);
            const insetY = Math.max(0, (th - video.videoHeight * scale) / 2);
            // Vars live on the label, not the tile: Blazor re-renders rewrite the tile's
            // style attribute (GetTileStyle) and would wipe them.
            label.style.setProperty("--video-inset-x", insetX.toFixed(1) + "px");
            label.style.setProperty("--video-inset-y", insetY.toFixed(1) + "px");
        }
    };

    window.clipViewer._framingObserver?.disconnect?.();
    const ro = new ResizeObserver(update);
    ro.observe(gridEl);
    for (const tile of gridEl.querySelectorAll(".grid-tile")) {
        ro.observe(tile);
    }
    window.clipViewer._framingObserver = ro;

    // loadedmetadata does not bubble; a capture listener on the grid still sees it
    gridEl.addEventListener("loadedmetadata", update, true);
    update();
};
