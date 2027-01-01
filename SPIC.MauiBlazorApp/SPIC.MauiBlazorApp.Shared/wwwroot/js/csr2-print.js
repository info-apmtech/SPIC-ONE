// Prints a complete HTML document from a hidden frame (no popup window needed).
export function printHtml(html) {
    document.getElementById('csr2-print-frame')?.remove();
    const frame = document.createElement('iframe');
    frame.id = 'csr2-print-frame';
    frame.style.cssText = 'position:fixed;right:0;bottom:0;width:0;height:0;border:0';
    frame.onload = async () => {
        const doc = frame.contentDocument;
        // Logos must be loaded before the print dialog renders the page.
        await Promise.all([...doc.images].map(i => i.complete ? null : new Promise(done => { i.onload = i.onerror = done; })));
        frame.contentWindow.focus();
        frame.contentWindow.print();
    };
    frame.srcdoc = html;
    document.body.appendChild(frame);
}
