export function showReceipt(bytes, type, name, download) {
    const allowed = ["application/pdf", "image/jpeg", "image/png", "image/webp"];
    if (!allowed.includes(type)) throw new Error("Unsupported receipt format.");
    const url = URL.createObjectURL(new Blob([bytes], { type }));
    if (download) {
        const a = document.createElement("a");
        a.href = url; a.download = name; document.body.append(a); a.click(); a.remove();
        setTimeout(() => URL.revokeObjectURL(url), 60000);
        return;
    }
    const dialog = document.createElement("dialog");
    dialog.style.cssText = "width:min(960px,94vw);height:85vh;border:1px solid #ddd;border-radius:10px;padding:12px;";
    const header = document.createElement("div");
    header.style.cssText = "display:flex;align-items:center;justify-content:space-between;gap:12px;margin-bottom:10px;";
    const title = document.createElement("strong"); title.textContent = name;
    const close = document.createElement("button"); close.type = "button"; close.textContent = "Close";
    close.className = "btn btn-sm btn-outline-secondary"; close.onclick = () => dialog.close();
    header.append(title, close);
    const preview = document.createElement(type === "application/pdf" ? "iframe" : "img");
    preview.src = url; preview.title = name; preview.style.cssText = "width:100%;height:calc(100% - 48px);border:0;object-fit:contain;";
    if (preview.tagName === "IMG") preview.alt = name;
    dialog.append(header, preview); document.body.append(dialog);
    dialog.addEventListener("close", () => { dialog.remove(); URL.revokeObjectURL(url); }, { once: true });
    try { dialog.showModal(); } catch (e) { dialog.remove(); URL.revokeObjectURL(url); throw e; }
}
