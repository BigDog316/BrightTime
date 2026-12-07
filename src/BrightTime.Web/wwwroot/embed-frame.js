// Inside a widget's frame (D150): tells the partner's page how tall the widget is, so its
// iframe can fit it without a scrollbar. Only a height leaves the frame; embed.js on the
// partner's page checks it came from this frame.
(function () {
    "use strict";
    if (window.parent === window) {
        return;
    }

    // The body's height, not the document's: the document's scrollHeight is never less than the
    // frame itself, so a widget that got shorter (a search that found less) would keep the frame
    // at its tallest (D201). The body has no margin and no height of its own (app.css), so its
    // height is the widget's; scrollHeight adds anything that overflows it.
    var last = 0;
    function tell() {
        var body = document.body;
        var height = Math.ceil(Math.max(body.scrollHeight, body.getBoundingClientRect().height));
        if (height !== last) {
            last = height;
            window.parent.postMessage({ type: "brighttime-widget-height", height: height }, "*");
        }
    }

    window.addEventListener("load", tell);
    if (typeof ResizeObserver === "function") {
        new ResizeObserver(tell).observe(document.body);
    } else {
        window.addEventListener("resize", tell);
    }
    tell();
})();
