// Compliance dashboard charts (Components/Compliance/CmpDonut.razor, CmpLineChart.razor).
// A classic script on window.cmpCharts, loaded by both hosts right after the vendored Chart.js global
// (Web Components/App.razor, phone wwwroot/index.html), like the sibling js/chart.js.
// Every chart is addressed by its canvas id: a render destroys the chart already on that canvas first,
// so a Blazor re-render never stacks two charts; destroy() is called when the component is disposed.
// Colours come from the --cmp-* variables in css/Compliance.css; prefers-reduced-motion turns animation off.
(function () {
    'use strict';

    const charts = new Map();

    function cssVar(name, fallback) {
        try {
            const v = getComputedStyle(document.documentElement).getPropertyValue(name).trim();
            return v || fallback;
        } catch (e) { return fallback; }
    }

    function reducedMotion() {
        try { return window.matchMedia('(prefers-reduced-motion: reduce)').matches; } catch (e) { return false; }
    }

    function animation() {
        return reducedMotion() ? false : { duration: 450 };
    }

    function tooltip() {
        return {
            backgroundColor: '#ffffff',
            titleColor: cssVar('--cmp-text', '#1f2a30'),
            bodyColor: cssVar('--cmp-label', '#4b5563'),
            borderColor: cssVar('--cmp-line', '#e5e7eb'),
            borderWidth: 1,
            padding: 10,
            displayColors: true,
            boxPadding: 4
        };
    }

    function destroy(id) {
        try {
            const existing = charts.get(id);
            if (existing) existing.destroy();
            charts.delete(id);
            const canvas = document.getElementById(id);
            const orphan = canvas && typeof Chart !== 'undefined' ? Chart.getChart(canvas) : null;
            if (orphan) orphan.destroy();
        } catch (e) { /* canvas already gone */ }
    }

    function canvasFor(id) {
        destroy(id);
        const canvas = document.getElementById(id);
        if (!canvas || typeof Chart === 'undefined') return null;
        return canvas;
    }

    // segments: [{ label, value, colorVar, fallback }]
    function donut(id, segments) {
        try {
            const canvas = canvasFor(id);
            if (!canvas) return false;
            const list = segments || [];
            const chart = new Chart(canvas.getContext('2d'), {
                type: 'doughnut',
                data: {
                    labels: list.map(s => s.label),
                    datasets: [{
                        data: list.map(s => s.value),
                        backgroundColor: list.map(s => cssVar(s.colorVar, s.fallback)),
                        borderColor: '#ffffff',
                        borderWidth: 3,
                        hoverOffset: 6
                    }]
                },
                options: {
                    responsive: true,
                    maintainAspectRatio: false,
                    cutout: '72%',
                    animation: animation(),
                    plugins: { legend: { display: false }, tooltip: tooltip() }
                }
            });
            charts.set(id, chart);
            return true;
        } catch (e) { return false; }
    }

    // A single series: area line (kind 'line') or vertical bars (kind 'bar').
    function series(id, kind, labels, values, seriesLabel, colorVar, fallback) {
        try {
            const canvas = canvasFor(id);
            if (!canvas) return false;
            const color = cssVar(colorVar || '--cmp-green', fallback || '#0b6b3a');
            const ctx = canvas.getContext('2d');
            let fill = color;
            if (kind === 'line') {
                const h = canvas.clientHeight || 240;
                const g = ctx.createLinearGradient(0, 0, 0, h);
                g.addColorStop(0, hexToRgba(color, 0.22));
                g.addColorStop(1, hexToRgba(color, 0.01));
                fill = g;
            }
            const chart = new Chart(ctx, {
                type: kind === 'bar' ? 'bar' : 'line',
                data: {
                    labels: labels || [],
                    datasets: [{
                        label: seriesLabel || '',
                        data: values || [],
                        borderColor: color,
                        backgroundColor: kind === 'bar' ? hexToRgba(color, 0.85) : fill,
                        borderWidth: kind === 'bar' ? 0 : 2.5,
                        borderRadius: kind === 'bar' ? 6 : 0,
                        maxBarThickness: 36,
                        fill: kind !== 'bar',
                        tension: 0.32,
                        cubicInterpolationMode: 'monotone',
                        pointRadius: 4,
                        pointHoverRadius: 6,
                        pointBackgroundColor: color,
                        pointBorderColor: '#ffffff',
                        pointBorderWidth: 2
                    }]
                },
                options: {
                    responsive: true,
                    maintainAspectRatio: false,
                    animation: animation(),
                    interaction: { mode: 'index', intersect: false },
                    plugins: { legend: { display: false }, tooltip: tooltip() },
                    scales: {
                        x: {
                            grid: { display: false },
                            border: { color: cssVar('--cmp-line', '#e5e7eb') },
                            ticks: { color: cssVar('--cmp-muted', '#6b7780'), font: { size: 11 }, maxRotation: 0, autoSkip: true }
                        },
                        y: {
                            beginAtZero: true,
                            border: { display: false },
                            grid: { color: '#f1f4f8' },
                            ticks: { color: cssVar('--cmp-muted', '#6b7780'), font: { size: 11 }, precision: 0, maxTicksLimit: 5 }
                        }
                    }
                }
            });
            charts.set(id, chart);
            return true;
        } catch (e) { return false; }
    }

    function hexToRgba(color, alpha) {
        const m = /^#?([0-9a-f]{6})$/i.exec((color || '').trim());
        if (!m) return color;
        const n = parseInt(m[1], 16);
        return 'rgba(' + ((n >> 16) & 255) + ',' + ((n >> 8) & 255) + ',' + (n & 255) + ',' + alpha + ')';
    }

    window.cmpCharts = {
        donut: donut,
        line: function (id, labels, values, seriesLabel, colorVar, fallback) { return series(id, 'line', labels, values, seriesLabel, colorVar, fallback); },
        bar: function (id, labels, values, seriesLabel, colorVar, fallback) { return series(id, 'bar', labels, values, seriesLabel, colorVar, fallback); },
        destroy: destroy
    };
})();
