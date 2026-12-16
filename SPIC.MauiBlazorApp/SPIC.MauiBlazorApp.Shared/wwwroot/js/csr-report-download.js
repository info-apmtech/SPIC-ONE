export async function downloadReport(fileName, streamReference) {
    const bytes = await streamReference.arrayBuffer();
    const blob = new Blob([bytes], { type: 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet' });
    const url = URL.createObjectURL(blob);
    const anchor = document.createElement('a');
    anchor.href = url;
    anchor.download = fileName;
    document.body.appendChild(anchor);
    anchor.click();
    anchor.remove();
    setTimeout(() => URL.revokeObjectURL(url), 30000);
}

export async function exportTable(action, name, headers, rows) {
    const all = [headers, ...rows];
    if (action === 'copy') {
        await navigator.clipboard.writeText(all.map(r => r.map(v => String(v ?? '').replace(/[\t\r\n]/g, ' ')).join('\t')).join('\n'));
        return;
    }
    if (action === 'csv') {
        const cell = v => { let s = String(v ?? ''); if (/^[\s]*[=+@-]/.test(s) && !/^-?\d+(\.\d+)?$/.test(s)) s = "'" + s; return '"' + s.replace(/"/g, '""') + '"'; };
        const blob = new Blob(['\ufeff', all.map(r => r.map(cell).join(',')).join('\r\n')], {type:'text/csv;charset=utf-8'});
        const url = URL.createObjectURL(blob), a = document.createElement('a');
        a.href = url; a.download = name + '.csv'; document.body.appendChild(a); a.click(); a.remove(); setTimeout(() => URL.revokeObjectURL(url), 30000); return;
    }
    // PDF uses the browser print dialog's Save as PDF option, not a server PDF generator.
    const w = window.open('', '_blank');
    if (!w) throw new Error('Allow popups to print or save as PDF.');
    const d = w.document; d.title = name;
    const style = d.createElement('style'); style.textContent = '@page{size:landscape;margin:8mm} body{font-family:Arial} table{border-collapse:collapse;font-size:9px} th,td{border:1px solid #ccc;padding:4px;overflow-wrap:anywhere} th{background:#eee} thead{display:table-header-group}'; d.head.appendChild(style);
    const h = d.createElement('h2'); h.textContent = name; d.body.appendChild(h);
    const table = d.createElement('table');
    const append = (section, values, tag) => {const tr = d.createElement('tr'); for (const value of values) {const td=d.createElement(tag);td.textContent=value ?? '';tr.appendChild(td);}section.appendChild(tr);};
    const head = table.createTHead(); append(head, headers, 'th'); const body=table.createTBody(); rows.forEach(r=>append(body,r,'td')); d.body.appendChild(table); w.focus(); w.print();
}
