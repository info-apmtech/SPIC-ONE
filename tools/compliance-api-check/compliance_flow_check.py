"""
Compliance certificate + approval flow check (LOCAL database only, never the live API).

    python tools/compliance-api-check/compliance_flow_check.py --base http://localhost:5131

Users (local spicone_dev only; password defaults to the shared QA one, override with --password):
  qa.admin      Admin role                              -> every permission, every stage
  qa.cmpentry   "QA Compliance Entry" (Certificates View/Entry), state 1 -> creates, edits, renews
  qa.cmpappr    "QA Compliance Approver"   -> made the State approver by this check
  qa.cmpgov     "QA Compliance Gov Approver" (id 12) -> made the Government approver by this check
  qa.cmpwatch   "QA Compliance Watcher" (id 13) -> made the watcher by this check
  qa.mo         no Compliance permission
The check sets the Compliance settings for the run and restores them afterwards. It removes every row it
creates (Compliance* tables only, names prefixed "CHK Flow"), its notifications and the uploaded files, so it can be re-run.
Email stays off unless Compliance__EmailEnabled=true is set on the API, so no mail is sent; the log shows
"Compliance mail skipped (Compliance:EmailEnabled is off)". Do not turn it on against the real SMTP settings.
Cleanup talks to the LOCAL database directly (--db), because approved certificates have no delete route.
"""
import argparse
import concurrent.futures
import datetime as dt
import os
import re
import shutil
import sys

import psycopg2
import requests

P = argparse.ArgumentParser()
P.add_argument("--base", default="http://localhost:5131/")
P.add_argument("--password", default="QaPass@2026#")
P.add_argument("--db", default="host=localhost port=5432 dbname=spicone_dev user=postgres password=1234")
# Compliance files live in the API's PRIVATE upload root (final fix wave #1), never under the shared Uploads tree.
P.add_argument("--uploads", default=os.path.join(os.path.dirname(__file__), "..", "..", "SpicAPI", "PrivateUploads", "Compliance"))
P.add_argument("--shared-uploads", default=os.path.join(os.path.dirname(__file__), "..", "..", "SpicAPI", "Uploads"))
A = P.parse_args()
if "localhost" not in A.base and "127.0.0.1" not in A.base:
    sys.exit("Refusing to run against a non-local API.")
if "host=localhost" not in A.db:
    sys.exit("Refusing to clean up a non-local database.")
BASE = A.base.rstrip("/") + "/api/Compliance/"
PASSED, FAILED = [], []
PREFIX = "CHK Flow"


def ok(cond, msg):
    (PASSED if cond else FAILED).append(msg)
    print(("  ok    " if cond else "  FAIL  ") + msg)
    return cond


def login(user):
    r = requests.post(A.base.rstrip("/") + "/api/Authentication/login", json={"userName": user, "password": A.password}, timeout=30)
    if r.status_code != 200:
        print(f"login {user} failed: {r.status_code} {r.text[:150]}")
        sys.exit(1)
    t = r.json().get("token") or r.json().get("Token")
    s = requests.Session()
    s.headers["Authorization"] = "Bearer " + (t[7:] if t.lower().startswith("bearer ") else t)
    return s


def call(s, method, path, **kw):
    return s.request(method, BASE + path, timeout=120, **kw)


def upload(s, cid, name, data, ctype="application/pdf"):
    return call(s, "POST", f"certificates/{cid}/files", files=[("files", (name, data, ctype))])


def detail(s, cid):
    return call(s, "GET", f"certificates/{cid}").json()


def row(s, cid, query=""):
    """The certificate's list row as the caller sees it (None when not listed)."""
    return next((x for x in call(s, "GET", f"certificates?pageSize=100{query}").json()["items"] if x["id"] == cid), None)


def flags(x):
    return None if x is None else (x["canEdit"], x["canDelete"], x["canRenew"])


def actions(d):
    return [h["action"] for h in d["history"]]


NT = dict(ApprovalNeeded=0, StageApproved=1, Rejected=2, Completed=3, ExpiringSoon=4, Expired=5)


def notes(s, cid, kind=None):
    """The caller's notifications for one certificate (optionally of one type), newest first."""
    items = call(s, "GET", "notifications?pageSize=100").json()["items"]
    return [n for n in items if n["certificateId"] == cid and (kind is None or n["type"] == kind)]


def unread(s):
    return call(s, "GET", "notifications/unread-count").json()["count"]


# enum values (integers on the wire)
DRAFT, P_STATE, P_CENTRAL, P_GOV, APPROVED, REJECTED = 0, 1, 2, 3, 4, 5
STATE, CENTRAL, GOV = 1, 2, 3
V_NA, V_VALID, V_SOON, V_EXPIRED = 0, 1, 2, 3
H = dict(Created=0, Edited=1, Submitted=2, Approved=3, Rejected=4, Resubmitted=5, Completed=6, RenewalStarted=7, FileAdded=8, FileRemoved=9)
PDF = b"%PDF-1.4\n% compliance flow check\n%%EOF\n"
TODAY = (dt.datetime.now(dt.timezone.utc) + dt.timedelta(hours=5, minutes=30)).date()

admin, entry, appr, gov, watch, plain = (login(u) for u in ("qa.admin", "qa.cmpentry", "qa.cmpappr", "qa.cmpgov", "qa.cmpwatch", "qa.mo"))
orig_settings = call(admin, "GET", "settings").json()
type_ids, spec_ids = [], []


def cleanup():
    print("cleanup")
    call(admin, "PUT", "settings", json=orig_settings)
    con = psycopg2.connect(A.db)
    cur = con.cursor()
    cur.execute('SELECT "Id" FROM "ComplianceDocumentTypes" WHERE "Name" LIKE %s', (PREFIX + "%",))
    tids = [r[0] for r in cur.fetchall()]
    cur.execute('SELECT "Id" FROM "ComplianceCertificates" WHERE "DocumentTypeId" = ANY(%s)', (tids,))
    cids = [r[0] for r in cur.fetchall()]
    cur.execute('DELETE FROM "ComplianceNotifications" WHERE "CertificateId" = ANY(%s)', (cids,))
    cur.execute('DELETE FROM "ComplianceCertificateHistories" WHERE "CertificateId" = ANY(%s)', (cids,))
    cur.execute('DELETE FROM "ComplianceCertificateFiles" WHERE "CertificateId" = ANY(%s)', (cids,))
    cur.execute('DELETE FROM "ComplianceCertificates" WHERE "Id" = ANY(%s)', (cids,))
    cur.execute('DELETE FROM "ComplianceDocumentTypeFields" WHERE "DocumentTypeId" = ANY(%s)', (tids,))
    cur.execute('DELETE FROM "ComplianceDocumentTypes" WHERE "Id" = ANY(%s)', (tids,))
    cur.execute('DELETE FROM "ComplianceSpecialties" WHERE "Name" LIKE %s', (PREFIX + "%",))
    if not any(v for v in orig_settings.values()):
        # There was no settings row before the run; the restoring PUT created an all-empty one.
        cur.execute('DELETE FROM "ComplianceSettingStates" WHERE "SettingId" = 1')
        cur.execute('DELETE FROM "ComplianceSettings" WHERE "Id" = 1')
    con.commit()
    con.close()
    for cid in cids:
        shutil.rmtree(os.path.join(A.uploads, str(cid)), ignore_errors=True)
    ok(call(admin, "GET", "settings").json() == orig_settings, f"settings restored; removed {len(cids)} certificates, {len(tids)} types")


def fields(visible_required, visible_optional=()):
    out = []
    for k in range(10):
        out.append({"fieldKey": k, "isVisible": k in visible_required or k in visible_optional,
                    "isRequired": k in visible_required, "sortOrder": k})
    return out


try:
    cleanup()  # leftovers of an aborted earlier run
    PASSED.clear()

    print("setup")
    dl = {x["name"]: x["id"] for x in call(admin, "GET", "lookups/designations").json()}
    appr_desig, gov_desig, watch_desig = dl["QA Compliance Approver"], dl["QA Compliance Gov Approver"], dl["QA Compliance Watcher"]
    settings = {"stateApproverDesignationId": appr_desig, "centralApproverDesignationId": None,
                "governmentApproverDesignationId": gov_desig, "watcherDesignationId": watch_desig, "stateApproverStateIds": []}
    ok(call(admin, "PUT", "settings", json=settings).status_code == 200, "settings: State = Approver, Government = Gov Approver, watcher set")
    base_unread = {n: unread(u) for n, u in (("entry", entry), ("appr", appr), ("gov", gov), ("watch", watch))}
    # State, Region, HQ, Entity, Specialty, dates, reminder, upload visible; State, dates, reminder, upload required
    t = call(admin, "POST", "document-types", json={
        "name": f"{PREFIX} State+Gov", "defaultReminderDays": 30, "requiresStateApproval": True,
        "requiresGovernmentApproval": True, "fields": fields({0, 5, 6, 7, 8}, {1, 2, 3, 4, 9})})
    ok(t.status_code == 200, "type with State + Government approvals created")
    tid = t.json()["id"]
    type_ids.append(tid)
    t0 = call(admin, "POST", "document-types", json={
        "name": f"{PREFIX} No approval", "defaultReminderDays": 10, "fields": fields({0, 5, 6}, {9})}).json()
    type_ids.append(t0["id"])
    sp = call(admin, "POST", "specialties", json={"name": f"{PREFIX} Spec"}).json()
    spec_ids.append(sp["id"])
    # The first state (by name) that has a region, an HQ and a dealer under that HQ: a state added only for other
    # tests (e.g. one with no dealers) must not be picked just because it sorts first.
    sid = region = hq = dealer = None
    for st in call(entry, "GET", "lookups/states").json():
        for rg in call(entry, "GET", f"lookups/regions?stateId={st['id']}").json():
            for h in call(entry, "GET", f"lookups/headquarters?regionId={rg['id']}").json():
                ds = call(entry, "GET", f"lookups/dealers?stateId={st['id']}&regionId={rg['id']}&hqId={h['id']}").json()
                if ds:
                    sid, region, hq, dealer = st["id"], rg, h, ds[0]
                    break
            if sid: break
        if sid: break
    if not sid:
        sys.exit("No state with a region, an HQ and a dealer in the local database.")

    print("access")
    ok(call(plain, "GET", "certificates").status_code == 403, "no-compliance user: list -> 403")
    ok(call(plain, "POST", "certificates", json={"documentTypeId": tid}).status_code == 403, "no-compliance user: create -> 403")
    ok(call(appr, "POST", "certificates", json={"documentTypeId": tid}).status_code == 403, "approver without Entry: create -> 403")
    ok(call(plain, "GET", "approvals?stage=1").status_code == 403, "no-compliance user: approvals -> 403")
    ok(call(entry, "GET", "approvals?stage=1").status_code == 403, "entry user (no stage): approvals queue -> 403")
    ok(call(appr, "GET", "approvals?stage=3").status_code == 403, "State approver: Government queue -> 403")

    print("create + validation")
    body = {"documentTypeId": tid, "stateId": sid, "regionId": region["id"], "headquarterId": hq["id"],
            "entityDealerId": dealer["id"], "specialtyId": sp["id"], "dateOfIssue": "2026-01-01",
            "dateOfExpiry": (TODAY + dt.timedelta(days=21)).isoformat(), "reminderDays": 30, "remarks": "flow", "submit": True}
    bad = dict(body, dateOfIssue="2027-06-01", dateOfExpiry="2027-01-01")
    ok(call(entry, "POST", "certificates", json=bad).status_code == 400, "expiry before issue -> 400")
    ok(call(entry, "POST", "certificates", json=dict(body, regionId=999999)).status_code == 400, "unknown region -> 400")
    ok(call(entry, "POST", "certificates", json=dict(body, headquarterId=999999)).status_code == 400, "unknown HQ -> 400")
    r = call(entry, "POST", "certificates", json=dict(body, stateId=999999))
    ok(r.status_code == 400, "unknown state -> 400")
    inactive = [d for d in call(admin, "GET", "lookups/dealers?q=Terminated").json()]
    ok(call(entry, "POST", "certificates", json=dict(body, entityDealerId=309)).status_code == 400 and not any(d["id"] == 309 for d in inactive),
       "terminated dealer as entity -> 400")
    ok(call(entry, "POST", "certificates", json=dict(body, documentTypeId=999999)).status_code == 400, "unknown type -> 400")
    r = call(entry, "POST", "certificates", json=dict(body, regionId=None, submit=False))
    ok(r.status_code == 200 and r.json()["headquarterId"] == hq["id"], "HQ checked against the State when Region is empty -> 200")
    ok(call(entry, "DELETE", f"certificates/{r.json()['id']}").status_code == 200, "that draft deleted")
    # Final fix wave #2: State left out but Region / HQ sent -> the state is taken from them (and state-checked).
    r = call(entry, "POST", "certificates", json=dict(body, stateId=None, headquarterId=None, submit=False))
    ok(r.status_code == 200 and r.json()["stateId"] == sid and r.json()["regionId"] == region["id"],
       f"State omitted, Region sent -> state derived from the region ({r.status_code} {r.text[:100]})")
    if r.status_code == 200:
        call(entry, "DELETE", f"certificates/{r.json()['id']}")
    r = call(entry, "POST", "certificates", json=dict(body, stateId=None, regionId=None, submit=False))
    ok(r.status_code == 200 and r.json()["stateId"] == sid and r.json()["headquarterId"] == hq["id"],
       f"State and Region omitted, HQ sent -> state derived from the HQ ({r.status_code} {r.text[:100]})")
    if r.status_code == 200:
        call(entry, "DELETE", f"certificates/{r.json()['id']}")
    other = next(((st, rg) for st in call(admin, "GET", "lookups/states").json() if st["id"] != sid
                  for rg in call(admin, "GET", f"lookups/regions?stateId={st['id']}").json()[:1]), None)
    if other:
        r = call(entry, "POST", "certificates", json=dict(body, regionId=other[1]["id"], headquarterId=None, submit=False))
        ok(r.status_code == 400 and "does not belong to the selected state" in r.json().get("message", ""),
           f"Region of another state than the sent State -> 400 ({r.status_code} {r.text[:100]})")
        r = call(entry, "POST", "certificates", json=dict(body, stateId=None, regionId=other[1]["id"], headquarterId=None, submit=False))
        ok(r.status_code == 400 and "own state" in r.json().get("message", ""),
           f"State omitted, Region outside the creator's state -> 400 own-state rule ({r.status_code} {r.text[:100]})")
    else:
        ok(False, "a second state with a region exists for the derived-state checks")
    r = call(entry, "POST", "certificates", json=body)
    ok(r.status_code == 200, f"create (submit=true, file required) -> {r.status_code}")
    c1 = r.json()
    cid = c1["id"]
    ok(c1["status"] == DRAFT, "type needs a file -> saved as Draft, not submitted")
    ok(c1["entityName"] == dealer["name"] and c1["entityCode"] == (dealer["code"] or dealer["greenStarCode"]), "dealer name + code snapshotted")
    ok(c1["documentTypeName"] == f"{PREFIX} State+Gov" and c1["stateName"] and c1["regionName"] and c1["headquarterName"]
       and c1["specialtyName"] == f"{PREFIX} Spec" and c1["createdByName"], "display names filled")
    ok(c1["reqState"] and c1["reqGovernment"] and not c1["reqCentral"] and [s["stage"] for s in c1["stages"]] == [STATE, GOV],
       "draft shows the type's chain State -> Government")
    ok(c1["canEdit"] and c1["canDelete"] and not c1["canApprove"] and not c1["canRenew"], "creator flags on a draft")
    ok(c1["canSubmit"] and c1["canUpload"], "creator with Entry: CanSubmit and CanUpload")
    ok(flags(row(entry, cid, f"&typeId={tid}")) == (True, True, False), "list row (creator's draft): CanEdit, CanDelete, not CanRenew")
    ok(flags(row(admin, cid, f"&typeId={tid}")) == (True, False, False), "list row (admin, not the creator): CanEdit only, no delete")
    ok(call(entry, "POST", f"certificates/{cid}/submit").status_code == 400, "submit without the required file -> 400")

    print("files")
    r = upload(entry, cid, "evil.exe", b"MZ", "application/octet-stream")
    ok(r.status_code == 400, f".exe upload -> {r.status_code}")
    r = upload(entry, cid, "big.pdf", PDF + b"0" * (11 * 1024 * 1024))
    ok(r.status_code == 400, f"11 MB upload -> {r.status_code}")
    stored = lambda: len(os.listdir(os.path.join(A.uploads, str(cid)))) if os.path.isdir(os.path.join(A.uploads, str(cid))) else 0
    n0 = stored()
    r = upload(entry, cid, "fake.pdf", b"hello, not a pdf")
    ok(r.status_code == 400 and r.json().get("message") == "fake.pdf does not look like a valid .pdf file.",
       f"fake .pdf (wrong first bytes) -> 400 with the message ({r.status_code} {r.text[:120]})")
    r = call(entry, "POST", f"certificates/{cid}/files", files=[("files", ("good.pdf", PDF, "application/pdf")),
                                                                ("files", ("photo.png", b"GIF89a....", "image/png"))])
    ok(r.status_code == 400 and "photo.png" in r.json().get("message", ""), "batch with one fake .png -> 400")
    ok(detail(entry, cid)["files"] == [] and stored() == n0, "refused uploads store nothing (no row, no file)")
    for name, data, ctype in (("scan.jpg", b"\xff\xd8\xff\xe0JFIF", "image/jpeg"), ("scan.webp", b"RIFF\x10\x00\x00\x00WEBPVP8 ", "image/webp"),
                              ("old.doc", b"\xd0\xcf\x11\xe0\xa1\xb1\x1a\xe1", "application/msword")):
        r = upload(entry, cid, name, data, ctype)
        ok(r.status_code == 200, f"real {name} header accepted -> {r.status_code}")
        if r.status_code == 200:
            call(entry, "DELETE", f"certificates/{cid}/files/{r.json()[0]['id']}")
    r = upload(entry, cid, "licence.pdf", PDF)
    ok(r.status_code == 200 and r.json()[0]["fileName"] == "licence.pdf", "pdf upload -> 200")
    f1 = r.json()[0]["id"]
    # Final fix wave #1: stored under the private root with the full GUID; the generic Uploads routes cannot reach it.
    names = os.listdir(os.path.join(A.uploads, str(cid))) if os.path.isdir(os.path.join(A.uploads, str(cid))) else []
    ok(any(re.fullmatch(r"\d{17}_[0-9a-f]{32}_licence\.pdf", n) for n in names),
       f"file stored in PrivateUploads/Compliance/{cid} with the full 32-character GUID ({names})")
    ok(not os.path.exists(os.path.join(A.shared_uploads, "Compliance", str(cid))), "nothing stored under the shared Uploads/Compliance")
    stored_name = next((n for n in names if n.endswith("_licence.pdf")), "x.pdf")
    raw = A.base.rstrip("/") + "/api/DealerFile/view/"
    for path in (f"Compliance/{cid}/{stored_name}", f"..%2FPrivateUploads%2FCompliance%2F{cid}%2F{stored_name}"):
        g = entry.get(raw + path, timeout=60)
        ok(g.status_code == 404 and g.content != PDF, f"generic api/DealerFile/view/{path[:40]}... cannot serve it -> {g.status_code}")
    g = entry.request("DELETE", A.base.rstrip("/") + "/api/DealerFile/delete", params={"filePath": f"Compliance/{cid}/{stored_name}"}, timeout=60)
    ok(os.path.exists(os.path.join(A.uploads, str(cid), stored_name)), f"generic api/DealerFile/delete leaves it on disk ({g.status_code})")
    g = call(entry, "GET", f"certificates/files/{f1}")
    ok(g.status_code == 200 and g.content == PDF, "upload -> download through the Compliance route still works")
    for odd in ("a..b.pdf", "x...y.pdf", "scan 10:30.pdf", "..\\..\\evil.pdf", "../up.pdf"):
        r = upload(entry, cid, odd, PDF)
        ok(r.status_code == 200, f"upload '{odd}' -> {r.status_code}")
        if r.status_code != 200:
            continue
        fid = r.json()[0]["id"]
        g = call(entry, "GET", f"certificates/files/{fid}")
        ok(g.status_code == 200 and g.content == PDF, f"'{odd}' downloads -> {g.status_code}")
        ok(g.headers.get("x-content-type-options") == "nosniff" and "attachment" not in g.headers.get("content-disposition", ""),
           f"'{odd}': nosniff, pdf served inline")
        ok(call(entry, "DELETE", f"certificates/{cid}/files/{fid}").status_code == 200, f"'{odd}' deletes -> 200")
        ok(not any(f["id"] == fid for f in detail(entry, cid)["files"]), f"'{odd}' gone after delete")
    r = upload(entry, cid, "notes.docx", b"PK\x03\x04docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document")
    fid = r.json()[0]["id"]
    g = call(entry, "GET", f"certificates/files/{fid}")
    ok(g.status_code == 200 and g.headers.get("x-content-type-options") == "nosniff"
       and g.headers.get("content-disposition", "").startswith("attachment"), "docx is always served as an attachment, nosniff")
    ok("attachment" in call(entry, "GET", f"certificates/files/{f1}?download=true").headers.get("content-disposition", ""), "pdf ?download=true -> attachment")
    call(entry, "DELETE", f"certificates/{cid}/files/{fid}")
    ok(not [n for n in os.listdir(os.path.join(A.uploads, str(cid))) if ".." in n or ":" in n],
       "no stored name contains '..' or ':'")
    r = upload(entry, cid, "extra.png", b"\x89PNG\r\n", "image/png")
    ok(r.status_code == 200, "real small png accepted -> 200")
    f_extra = r.json()[0]["id"]
    ok(call(entry, "DELETE", f"certificates/{cid}/files/{f_extra}").status_code == 200, "draft: creator removes a file -> 200")
    ok(all(f["id"] != f_extra for f in detail(entry, cid)["files"]), "draft removal is a hard delete (row gone)")
    r = call(entry, "GET", f"certificates/files/{f1}")
    ok(r.status_code == 200 and r.content == PDF and r.headers["content-type"].startswith("application/pdf"), "creator downloads the file")
    ok(call(appr, "GET", f"certificates/files/{f1}").status_code == 404, "approver cannot see a draft's file -> 404")
    ok(call(plain, "GET", f"certificates/files/{f1}").status_code == 403, "no-compliance user: file -> 403")
    ok(call(entry, "GET", "certificates/files/999999").status_code == 404, "unknown file id -> 404")
    ok(call(entry, "GET", "certificates/files/..%2F..%2Fappsettings.json").status_code == 404, "path traversal file id -> 404")
    ok(call(entry, "GET", "certificates/files/1%2F..%2F..%2Fappsettings.json").status_code == 404, "path traversal with numeric prefix -> 404")
    ok(call(entry, "DELETE", f"certificates/{cid}/files/999999").status_code == 404, "delete unknown file -> 404")
    ok(call(appr, "GET", f"certificates/{cid}").status_code == 404, "approver cannot open a draft -> 404")
    ok(upload(appr, cid, "x.pdf", PDF).status_code == 404, "approver cannot upload to a draft -> 404")

    print("submit")
    call(admin, "PUT", "settings", json=dict(settings, governmentApproverDesignationId=None))
    r = call(entry, "POST", f"certificates/{cid}/submit")
    ok(r.status_code == 400 and "Government" in r.json().get("message", ""), "submit with no Government designation set -> 400")
    call(admin, "PUT", "settings", json=settings)
    r = call(entry, "POST", f"certificates/{cid}/submit")
    ok(r.status_code == 200 and r.json()["status"] == P_STATE and r.json()["pendingStage"] == STATE, "submit -> PendingState")
    ok(r.json()["submittedAt"] is not None and H["Submitted"] in actions(r.json()), "SubmittedAt set, history Submitted")
    ok(call(entry, "POST", f"certificates/{cid}/submit").status_code == 400, "second submit -> 400")
    na, nw = notes(appr, cid), notes(watch, cid)
    ok(len(na) == 1 and na[0]["type"] == NT["ApprovalNeeded"] and na[0]["title"] == "Approval needed" and not na[0]["isRead"],
       "submit: State approver gets 'Approval needed'")
    ok("State approval" in na[0]["message"] and "CHK Flow State+Gov" in na[0]["message"], f"message names type and stage: {na[0]['message']}")
    ok(len(nw) == 1 and nw[0]["type"] == NT["ApprovalNeeded"], "submit: watcher gets it too")
    created = dt.datetime.fromisoformat(na[0]["createdAt"][:19]).replace(tzinfo=dt.timezone.utc)
    ok(na[0]["createdAt"].endswith("Z") and abs((dt.datetime.now(dt.timezone.utc) - created).total_seconds()) < 300,
       f"notification time is a UTC instant close to now (final fix wave #7: {na[0]['createdAt']})")
    ok(not notes(entry, cid) and not notes(gov, cid), "submit: creator (actor) and Government approver get nothing yet")
    ok(unread(appr) == base_unread["appr"] + 1 and unread(watch) == base_unread["watch"] + 1, "unread counts +1 for State approver and watcher")
    ok(call(plain, "GET", "notifications").status_code == 403 and call(plain, "GET", "notifications/unread-count").status_code == 403,
       "no-compliance user: notifications -> 403")
    ok(call(entry, "POST", f"notifications/{na[0]['id']}/read").status_code == 404, "marking another user's notification -> 404")
    ok(call(entry, "POST", "notifications/999999999/read").status_code == 404, "unknown notification -> 404")
    ok(unread(appr) == base_unread["appr"] + 1, "unread unchanged after the refused marks")
    ok(call(entry, "PUT", f"certificates/{cid}", json=body).status_code == 400, "edit while pending -> 400")
    ok(call(entry, "DELETE", f"certificates/{cid}").status_code == 400, "delete after submit -> 400")
    # pending=true (Task 8: the dashboards' "Pending approval" card): any approval stage, nothing else.
    pend = call(entry, "GET", f"certificates?typeId={tid}&pending=true&pageSize=100").json()
    ok(any(x["id"] == cid for x in pend["items"]) and all(x["status"] in (P_STATE, P_CENTRAL, P_GOV) for x in pend["items"]),
       "list pending=true includes it and only pending statuses")
    by_stage = sum(call(entry, "GET", f"certificates?typeId={tid}&status={st}").json()["total"] for st in (P_STATE, P_CENTRAL, P_GOV))
    ok(pend["total"] == by_stage, f"pending=true total {pend['total']} == State + Central + Government {by_stage}")
    ok(upload(entry, cid, "late.pdf", PDF).status_code == 403, "creator upload while pending -> 403")

    print("state approval")
    ok(call(entry, "POST", f"approvals/{cid}/approve", json={"stage": STATE}).status_code == 403, "entry user approves -> 403")
    ok(call(gov, "POST", f"approvals/{cid}/approve", json={"stage": STATE}).status_code == 403, "Government approver approves State stage -> 403")
    ok(call(appr, "POST", f"approvals/{cid}/approve", json={"stage": GOV}).status_code == 403, "State approver approves Government stage -> 403")
    ok(call(gov, "GET", f"certificates/{cid}").status_code == 404, "Government approver cannot see it before its stage -> 404")
    d = detail(appr, cid)
    ok(d["canApprove"] and d["approveLabel"] == "Approve" and d["canUpload"] and not d["canEdit"], "State approver: CanApprove, label 'Approve'")
    q = call(appr, "GET", "approvals?stage=1&bucket=pending").json()
    ok(any(x["id"] == cid for x in q["items"]) and q["pageSize"] == 10, "State pending queue lists it (pageSize 10)")
    cnt = call(appr, "GET", "approvals/counts").json()
    ok(cnt["state"] >= 1 and cnt["government"] == 0 and cnt["central"] == 0, f"counts for State approver {cnt}")
    r = call(appr, "POST", f"approvals/{cid}/approve", json={"stage": STATE, "comments": "state ok"})
    ok(r.status_code == 200 and r.json()["status"] == P_GOV and r.json()["stateComments"] == "state ok", "State approve -> PendingGovernment")
    ok(call(appr, "POST", f"approvals/{cid}/approve", json={"stage": STATE}).status_code == 400, "second State approve -> 400 (no double advance)")
    ok(detail(admin, cid)["status"] == P_GOV, "still PendingGovernment after the repeated approve")
    ok(any(x["id"] == cid for x in call(appr, "GET", "approvals?stage=1&bucket=approved").json()["items"]), "State 'approved by me' bucket lists it")
    ok(not any(x["id"] == cid for x in call(appr, "GET", "approvals?stage=1&bucket=pending").json()["items"]), "no longer in State pending")
    ne = notes(entry, cid, NT["StageApproved"])
    ok(len(ne) == 1 and ne[0]["title"] == "Certificate approved" and "approved at State stage by" in ne[0]["message"]
       and "waiting for Government approval" in ne[0]["message"], f"State approve: creator told, next stage named: {ne[0]['message'] if ne else None}")
    ng = notes(gov, cid)
    ok(len(ng) == 1 and ng[0]["type"] == NT["ApprovalNeeded"] and "Government approval" in ng[0]["message"], "State approve: Government approver gets 'Approval needed'")
    ok(len(notes(appr, cid)) == 1, "State approve: the approver (actor) gets nothing new")
    nw = notes(watch, cid)
    ok(sorted(n["type"] for n in nw) == [NT["ApprovalNeeded"], NT["ApprovalNeeded"], NT["StageApproved"]],
       "State approve: watcher gets StageApproved + the next ApprovalNeeded (plus the submit one)")
    pg = call(watch, "GET", "notifications?unreadOnly=true&pageSize=2").json()
    ok(len(pg["items"]) == 2 and pg["pageSize"] == 2 and pg["total"] >= 3, "list paging honours pageSize")

    print("government approval")
    d = detail(gov, cid)
    ok(d["canApprove"] and d["approveLabel"] == "Approve & Complete", "Government approver: label 'Approve & Complete'")
    r = upload(gov, cid, "receipt.pdf", PDF)
    ok(r.status_code == 200, "pending-stage approver uploads -> 200")
    f_gov = r.json()[0]["id"]
    ok(call(entry, "DELETE", f"certificates/{cid}/files/{f_gov}").status_code == 403, "creator removes a file while pending -> 403")
    ok(call(gov, "DELETE", f"certificates/{cid}/files/{f_gov}").status_code == 200, "pending-stage approver removes a file -> 200")
    d = detail(gov, cid)
    fg = next(f for f in d["files"] if f["id"] == f_gov)
    ok(fg["isDeleted"] and fg["deletedAt"] and fg["deletedByName"], "after submit removal is a soft delete (kept, flagged)")
    ok(call(gov, "DELETE", f"certificates/{cid}/files/{f_gov}").status_code == 404, "removing it again -> 404")
    ok(H["FileAdded"] in actions(d) and H["FileRemoved"] in actions(d), "file add/remove written to history")
    r = call(gov, "POST", f"approvals/{cid}/approve", json={"stage": GOV, "comments": "gov ok", "checkList": "all docs", "feeReceiptNo": "FR-1"})
    ok(r.status_code == 200, f"Government approve -> {r.status_code}")
    d = r.json()
    ok(d["status"] == APPROVED and d["isCurrent"] and d["pendingStage"] is None, "status Approved, current")
    ok(d["checkList"] == "all docs" and d["feeReceiptNo"] == "FR-1" and d["governmentComments"] == "gov ok", "Government saves check list + fee receipt")
    ok(d["daysLeft"] == 21 and d["validity"] == V_SOON, f"validity computed: 21 days left within 30 -> Expiring soon ({d['daysLeft']}, {d['validity']})")
    ok([s["state"] for s in d["stages"]] == ["Approved", "Approved"], "stage trail Approved, Approved")
    ok(H["Completed"] in actions(d), "history Completed")
    ne = notes(entry, cid, NT["Completed"])
    ok(len(ne) == 1 and ne[0]["title"] == "Certificate approved and complete", "Government approve: creator gets 'approved and complete'")
    ok(len(notes(watch, cid, NT["Completed"])) == 1 and not notes(gov, cid, NT["Completed"]) and not notes(appr, cid, NT["Completed"]),
       "Government approve: watcher told; the actor and the State approver are not")
    r = call(entry, "POST", f"notifications/{ne[0]['id']}/read")
    ok(r.status_code == 200 and r.json()["isRead"] and r.json()["readAt"], "creator marks one notification read")
    ok(call(entry, "GET", "notifications?unreadOnly=true&pageSize=100").json()["total"] == unread(entry), "unread list and unread count agree")
    ok(call(gov, "POST", f"approvals/{cid}/approve", json={"stage": GOV}).status_code == 400, "approve an approved certificate -> 400")
    ok(call(gov, "POST", f"approvals/{cid}/reject", json={"stage": GOV, "comments": "x"}).status_code == 400, "reject an approved certificate -> 400")
    ok(any(x["id"] == cid for x in call(entry, "GET", f"certificates?typeId={tid}&validity=2").json()["items"]), "list validity=ExpiringSoon includes it")
    ok(not any(x["id"] == cid for x in call(entry, "GET", f"certificates?typeId={tid}&validity=1").json()["items"]), "list validity=Valid excludes it")
    ok(not any(x["id"] == cid for x in call(entry, "GET", f"certificates?typeId={tid}&pending=true").json()["items"]),
       "list pending=true excludes it once approved")

    print("renewal")
    ok(detail(entry, cid)["canRenew"], "CanRenew on the approved current version")
    ok(flags(row(entry, cid, f"&typeId={tid}")) == (False, False, True), "list row (approved current, creator): CanRenew only")
    ok(flags(row(gov, cid, f"&typeId={tid}")) in ((False, False, False), None), "list row (another user): no Edit / Delete / Renew")
    r = call(entry, "POST", f"certificates/{cid}/renew")
    ok(r.status_code == 200, f"renew -> {r.status_code}")
    rid = r.json()["id"]
    ok(call(entry, "POST", f"certificates/{cid}/renew").status_code == 400, "second renew while one is open -> 400")
    ok(call(entry, "POST", f"certificates/{rid}/renew").status_code == 400, "renewing the draft renewal -> 400")
    ok(not detail(entry, cid)["canRenew"], "CanRenew false while a renewal is open")
    ok(flags(row(entry, cid, f"&typeId={tid}")) == (False, False, False), "list row: CanRenew false while a renewal is open (same rule)")
    rd = detail(entry, rid)
    ok(rd["isRenewal"] and rd["versionNo"] == 2 and not rd["isCurrent"] and rd["status"] == DRAFT and rd["previousVersionId"] == cid,
       "renewal: version 2, Draft, not current")
    ok(rd["stateId"] == sid and rd["entityDealerId"] == dealer["id"] and rd["specialtyId"] == sp["id"]
       and rd["dateOfIssue"] is None and rd["dateOfExpiry"] is None and rd["files"] == [], "renewal pre-filled; dates and files left empty")
    ok(detail(entry, cid)["isCurrent"], "old version stays current")
    ok([v["versionNo"] for v in rd["versions"]] == [2, 1], "versions list shows both")
    ren = dict(body, dateOfIssue=TODAY.isoformat(), dateOfExpiry=(TODAY + dt.timedelta(days=400)).isoformat(), submit=False)
    ok(call(entry, "PUT", f"certificates/{rid}", json=ren).status_code == 200, "edit renewal dates")
    ok(call(entry, "PUT", f"certificates/{rid}", json=dict(ren, documentTypeId=t0["id"])).status_code == 400, "changing a renewal's type -> 400")
    r = upload(entry, rid, "renewed.pdf", PDF)
    g = call(entry, "GET", f"certificates/files/{r.json()[0]['id']}") if r.status_code == 200 else None
    ok(g is not None and g.status_code == 200 and g.content == PDF and os.path.isdir(os.path.join(A.uploads, str(rid))),
       "renewal's file is stored in the private root and opens")
    r = call(entry, "POST", f"certificates/{rid}/submit")
    ok(r.status_code == 200 and r.json()["status"] == P_STATE, "renewal submitted -> PendingState")
    ok(call(appr, "POST", f"approvals/{rid}/approve", json={"stage": STATE, "comments": "renewal state ok"}).json()["status"] == P_GOV,
       "renewal State approve -> PendingGovernment")
    ok(call(gov, "POST", f"approvals/{rid}/reject", json={"stage": GOV, "comments": " "}).status_code == 400, "reject without comments -> 400")
    ok(call(appr, "POST", f"approvals/{rid}/reject", json={"stage": GOV, "comments": "no"}).status_code == 403, "State approver rejects Government stage -> 403")
    r = call(gov, "POST", f"approvals/{rid}/reject", json={"stage": GOV, "comments": "fee receipt missing"})
    ok(r.status_code == 200 and r.json()["status"] == REJECTED and r.json()["rejectedStage"] == GOV
       and r.json()["rejectionReason"] == "fee receipt missing", "Government reject -> Rejected with reason")
    ok(any(x["id"] == rid for x in call(gov, "GET", "approvals?stage=3&bucket=rejected").json()["items"]), "Government 'rejected by me' bucket lists it")
    nr = notes(entry, rid, NT["Rejected"])
    ok(len(nr) == 1 and nr[0]["title"] == "Certificate rejected" and "rejected at Government stage" in nr[0]["message"]
       and "fee receipt missing" in nr[0]["message"], "reject: creator told with stage and reason")
    ok(len(notes(watch, rid, NT["Rejected"])) == 1 and not notes(gov, rid, NT["Rejected"]) and not notes(appr, rid, NT["Rejected"]),
       "reject: watcher told; the actor and the State approver are not")
    ok(detail(entry, cid)["isCurrent"] and detail(entry, rid)["canEdit"], "old version still current; creator may edit the rejected renewal")
    ok(call(entry, "POST", f"certificates/{cid}/renew").status_code == 400, "renew refused while the rejected renewal is open")

    print("config change mid-flight + resubmit")
    # Resubmit copies the type's flags as they are now (State + Government); the type is then switched to
    # Central-only, which must not re-route the renewal already in flight.
    r = call(entry, "PUT", f"certificates/{rid}", json=dict(ren, remarks="fixed", submit=True))
    ok(r.status_code == 200, f"edit + resubmit -> {r.status_code}")
    d = r.json()
    ok(d["status"] == P_STATE and d["rejectedStage"] is None and d["rejectionReason"] is None, "resubmit restarts at State, rejection cleared")
    ok(len(notes(appr, rid, NT["ApprovalNeeded"])) == 2, "resubmit: State approver gets another 'Approval needed'")
    ok(d["stateComments"] is None and d["governmentComments"] is None and all(s["state"] != "Approved" for s in d["stages"]),
       "per-stage comments/approvals cleared for the new round")
    ok(H["Resubmitted"] in actions(d) and any(h["comments"] == "renewal state ok" for h in d["history"]), "history: Resubmitted; earlier comments kept in history")
    r = call(admin, "PUT", f"configuration/{tid}", json={"id": tid, "requiresState": False, "requiresCentral": True,
                                                         "requiresGovernment": False, "reminderDays": 30, "isActive": True})
    ok(r.status_code == 200, "type reconfigured to Central-only while the renewal is in flight")
    r = call(appr, "POST", f"approvals/{rid}/approve", json={"stage": STATE})
    ok(r.status_code == 200 and r.json()["status"] == P_GOV, "in-flight renewal still goes State -> Government (not re-routed)")
    ok(detail(gov, rid)["approveLabel"] == "Approve & Complete", "Government is still its last stage")
    call(admin, "PUT", f"configuration/{tid}", json={"id": tid, "requiresState": True, "requiresCentral": False, "requiresGovernment": True, "reminderDays": 30,
                                                  "isActive": True})

    print("concurrent approve")
    with concurrent.futures.ThreadPoolExecutor(max_workers=2) as ex:
        codes = sorted(f.result().status_code for f in [ex.submit(call, gov, "POST", f"approvals/{rid}/approve", json={"stage": GOV}) for _ in range(2)])
    ok(codes == [200, 400], f"two simultaneous Government approves -> {codes} (one wins)")
    d = detail(entry, rid)
    ok(d["status"] == APPROVED and d["isCurrent"], "renewal approved and now current")
    old = detail(entry, cid)
    ok(not old["isCurrent"] and old["validity"] == V_NA and old["status"] == APPROVED, "old version no longer current (history), approval kept")
    ok(old["dateOfExpiry"] is not None and [s["state"] for s in old["stages"]] == ["Approved", "Approved"], "old version keeps its dates and trail")
    ok(sum(1 for h in d["history"] if h["action"] == H["Completed"]) == 1, "renewal completed exactly once")
    cur = call(entry, "GET", f"certificates?typeId={tid}&currentOnly=true").json()
    ok([x["id"] for x in cur["items"]] == [rid] and cur["total"] == 1, "currentOnly list shows only the renewal")
    ok(d["validity"] == V_VALID and any(x["id"] == rid for x in call(entry, "GET", f"certificates?typeId={tid}&validity=1").json()["items"]),
       "renewal is Valid (400 days left)")
    ok(call(entry, "POST", f"certificates/{cid}/renew").status_code == 400, "old (non-current) version cannot be renewed")
    ok(detail(entry, rid)["canRenew"], "new current version can be renewed")

    print("no approvals ticked")
    r = call(entry, "POST", "certificates", json={"documentTypeId": t0["id"], "stateId": sid, "dateOfIssue": "2026-01-01",
                                                 "dateOfExpiry": "2026-02-01", "submit": True})
    ok(r.status_code == 200 and r.json()["status"] == APPROVED and r.json()["isCurrent"], "type with no approvals -> Approved on submit")
    d0 = r.json()
    ok(d0["validity"] == V_EXPIRED and d0["reminderDays"] == 10 and d0["stages"] == [], "expired validity; default reminder days from the type")
    ok(H["Submitted"] in actions(d0) and H["Completed"] in actions(d0), "history Submitted + Completed")
    ok(d0["regionId"] is None and d0["entityDealerId"] is None, "hidden fields are not stored")
    ok(len(notes(watch, d0["id"], NT["Completed"])) == 1 and not notes(entry, d0["id"]), "no approval needed: only the watcher is told (the creator is the actor)")
    r = call(entry, "POST", f"certificates/{d0['id']}/renew")
    rid0 = r.json()["id"]
    call(entry, "PUT", f"certificates/{rid0}", json={"documentTypeId": t0["id"], "stateId": sid, "dateOfIssue": "2026-02-01",
                                                    "dateOfExpiry": "2027-02-01", "submit": True})
    ok(detail(entry, rid0)["isCurrent"] and not detail(entry, d0["id"])["isCurrent"], "no-approval renewal replaces the old version on submit")

    print("inactive document type (final fix wave #5)")
    t0_cfg = {"id": t0["id"], "requiresState": False, "requiresCentral": False, "requiresGovernment": False, "reminderDays": 10}
    r = call(entry, "POST", "certificates", json={"documentTypeId": t0["id"], "stateId": sid, "dateOfIssue": "2026-01-01",
                                                 "dateOfExpiry": "2027-01-01", "submit": False})
    ok(r.status_code == 200 and r.json()["status"] == DRAFT, "draft of the no-approval type saved")
    dx = r.json()["id"]
    dx_body = {"documentTypeId": t0["id"], "stateId": sid, "dateOfIssue": "2026-01-01", "dateOfExpiry": "2027-01-01"}
    ok(call(admin, "PUT", f"configuration/{t0['id']}", json=dict(t0_cfg, isActive=False)).status_code == 200, "type switched off")
    try:
        r = call(entry, "POST", f"certificates/{dx}/submit")
        ok(r.status_code == 400 and "inactive" in r.json().get("message", ""), f"submit a draft of an inactive type -> 400 ({r.status_code} {r.text[:100]})")
        r = call(entry, "PUT", f"certificates/{dx}", json=dict(dx_body, submit=True))
        ok(r.status_code == 400 and "inactive" in r.json().get("message", ""), f"edit & submit on an inactive type -> 400 ({r.status_code})")
        ok(detail(entry, dx)["status"] == DRAFT, "still a Draft after the refused submits")
        ok(call(entry, "PUT", f"certificates/{dx}", json=dict(dx_body, remarks="saved", submit=False)).status_code == 200,
           "saving (no submit) on an inactive type is still allowed")
        r = call(entry, "POST", f"certificates/{rid0}/renew")
        ok(r.status_code == 400 and "inactive" in r.json().get("message", ""), f"renew on an inactive type -> 400 ({r.status_code})")
    finally:
        call(admin, "PUT", f"configuration/{t0['id']}", json=dict(t0_cfg, isActive=True))
    r = call(entry, "POST", f"certificates/{dx}/submit")
    ok(r.status_code == 200 and r.json()["status"] == APPROVED, "type switched on again: submit -> 200")

    print("notifications read state")
    ok(unread(entry) >= 1, f"creator has unread notifications ({unread(entry)})")
    r = call(entry, "POST", "notifications/read-all")
    ok(r.status_code == 200 and r.json()["updated"] >= 1 and unread(entry) == 0, "read-all marks the caller's notifications read")
    ok(call(entry, "GET", "notifications?unreadOnly=true").json()["total"] == 0, "unreadOnly list is empty afterwards")
    ok(unread(watch) >= 1, "read-all by the creator did not touch the watcher's notifications")

    print("draft delete + visibility")
    r = call(admin, "POST", "certificates", json={"documentTypeId": tid, "stateId": sid, "submit": False})
    adm_draft = r.json()["id"]
    f_adm = upload(admin, adm_draft, "adm.pdf", PDF).json()[0]["id"]
    ok(call(appr, "GET", f"certificates/files/{f_adm}").status_code == 404, "approver: file of an invisible draft -> 404")
    ok(call(gov, "GET", f"certificates/{adm_draft}").status_code == 404, "Government approver: invisible draft -> 404")
    ok(call(entry, "DELETE", f"certificates/{adm_draft}").status_code == 403, "another user's draft: delete -> 403")
    ok(call(entry, "PUT", f"certificates/{adm_draft}", json={"documentTypeId": tid, "stateId": sid}).status_code == 403, "another user's draft: edit -> 403")
    ok(call(admin, "DELETE", f"certificates/{adm_draft}").status_code == 200, "creator deletes own draft -> 200")
    ok(call(admin, "GET", f"certificates/{adm_draft}").status_code == 404, "deleted draft is gone")
    ok(call(admin, "GET", f"certificates/files/{f_adm}").status_code == 404, "its file is gone")
    ok(not os.path.exists(os.path.join(A.uploads, str(adm_draft))), "its file and folder are removed from disk")
    ok(call(entry, "DELETE", f"certificates/{cid}").status_code == 400, "delete an approved certificate -> 400")
    lst = call(appr, "GET", "certificates?pageSize=500").json()
    ok(lst["pageSize"] == 100, "pageSize capped at 100")
    ok(all(x["status"] != DRAFT for x in lst["items"]), "approver list contains no drafts")
    ok(call(entry, "GET", "certificates?mine=true").json()["total"] >= 4, "mine=true lists my certificates")

finally:
    cleanup()

print(f"\n{len(PASSED)} checks passed, {len(FAILED)} failed")
for f in FAILED:
    print("  FAILED: " + f)
sys.exit(1 if FAILED else 0)
