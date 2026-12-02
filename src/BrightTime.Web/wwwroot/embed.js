// On a partner's page (D150), beside a widget's iframe: fits each iframe marked
// data-brighttime-widget to the height its widget reports. A message counts only if it
// comes from that iframe's own window and origin, and the height is kept between 120 and 6000.
(function () {
    "use strict";
    window.addEventListener("message", function (event) {
        var data = event.data;
        if (!data || data.type !== "brighttime-widget-height" || typeof data.height !== "number") {
            return;
        }

        var frames = document.querySelectorAll("iframe[data-brighttime-widget]");
        for (var i = 0; i < frames.length; i++) {
            var frame = frames[i];
            if (frame.contentWindow !== event.source) {
                continue;
            }

            var origin;
            try {
                origin = new URL(frame.src, document.baseURI).origin;
            } catch (e) {
                return;
            }

            if (origin === event.origin) {
                frame.style.height = Math.min(Math.max(Math.round(data.height), 120), 6000) + "px";
            }

            return;
        }
    });
})();
