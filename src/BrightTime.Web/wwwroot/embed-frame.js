// Inside a widget's frame (D150): tells the partner's page how tall the widget is, so its
// iframe can fit it without a scrollbar. Only a height leaves the frame; embed.js on the
// partner's page checks it came from this frame.
(function () {
    "use strict";
    if (window.parent === window) {
        return;
    }

    var last = 0;
    function tell() {
        var height = Math.ceil(document.documentElement.scrollHeight);
        if (height !== last) {
            last = height;
            window.parent.postMessage({ type: "brighttime-widget-height", height: height }, "*");
        }
    }

    window.addEventListener("load", tell);
    if (typeof ResizeObserver === "function") {
        new ResizeObserver(tell).observe(document.documentElement);
    } else {
        window.addEventListener("resize", tell);
    }
    tell();
})();
