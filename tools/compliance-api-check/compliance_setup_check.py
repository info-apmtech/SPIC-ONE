"""
Compliance setup API check (LOCAL database only, never the live API).

    python tools/compliance-api-check/compliance_setup_check.py --base http://localhost:5131

Users (local spicone_dev only; password defaults to the shared QA one, override with --password):
  qa.admin      Admin role                        -> passes every permission
  qa.cmpentry   designation "QA Compliance Entry"  (ComplianceCertificates.View/Entry, ComplianceDashboard.View)
  qa.cmpappr    designation "QA Compliance Approver" (ComplianceApprovals.View) - made State approver by the check
  qa.mo        designation "QA All Pages" (every page except Compliance) -> no Compliance permission
Creates and removes its own rows (names prefixed "CHK " and suffixed with a per-run stamp, so runs never collide).
Specialties cannot be deleted through the API: the check deactivates the ones it creates, and at start it removes
document types and deactivates specialties left by an earlier interrupted run. Safe to run twice in a row.
"""
import argparse
import sys
import time

import psycopg2
import requests

P = argparse.ArgumentParser()
P.add_argument("--base", default="http://localhost:5131/")
P.add_argument("--password", default="QaPass@2026#")
P.add_argument("--db", default="host=localhost port=5432 dbname=spicone_dev user=postgres password=1234")
A = P.parse_args()
if "localhost" not in A.base and "127.0.0.1" not in A.base:
    sys.exit("Refusing to run against a non-local API.")
if "host=localhost" not in A.db:
    sys.exit("Refusing to touch a non-local database.")
BASE = A.base.rstrip("/") + "/api/Compliance/"
PASSED, FAILED = [], []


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
    return s.request(method, BASE + path, timeout=60, **kw)


admin, entry, appr, plain = login("qa.admin"), login("qa.cmpentry"), login("qa.cmpappr"), login("qa.mo")

RUN = time.strftime("%H%M%S")  # unique per run: names this run creates never collide with an earlier run's rows
TYPE_A, TYPE_A2, TYPE_B = f"CHK Type A {RUN}", f"CHK Type A2 {RUN}", f"CHK Type B {RUN}"
SPEC, SPEC2 = f"CHK Spec {RUN}", f"CHK Spec 2 {RUN}"

# leftovers of an interrupted earlier run: delete its CHK document types, deactivate its CHK specialties
for t in call(admin, "GET", "document-types").json():
    if t["name"].startswith("CHK Type ") and t["certificateCount"] == 0:
        call(admin, "DELETE", f"document-types/{t['id']}")
for x in call(admin, "GET", "specialties").json():
    if x["name"].startswith("CHK Spec") and x["isActive"]:
        call(admin, "PATCH", f"specialties/{x['id']}/status", json={"isActive": False})

print("anonymous / no permission")
ok(requests.get(BASE + "me", timeout=30).status_code == 401, "me without token -> 401")
ok(call(plain, "GET", "document-types").status_code == 403, "no-permission user: GET document-types -> 403")
ok(call(plain, "GET", "configuration").status_code == 403, "no-permission user: GET configuration -> 403")
ok(call(plain, "GET", "settings").status_code == 403, "no-permission user: GET settings -> 403")
ok(call(plain, "PUT", "settings", json={}).status_code == 403, "no-permission user: PUT settings -> 403")
ok(call(plain, "POST", "document-types", json={"name": "CHK nope"}).status_code == 403, "no-permission user: POST document-types -> 403")
ok(call(plain, "POST", "specialties", json={"name": "CHK nope"}).status_code == 403, "no-permission user: POST specialties -> 403")
ok(call(entry, "POST", "document-types", json={"name": "CHK nope"}).status_code == 403, "Entry on Certificates only: POST document-types -> 403")
for path in ("document-types/active", "specialties/active", "lookups/states", "lookups/regions", "lookups/headquarters", "lookups/dealers"):
    ok(call(plain, "GET", path).status_code == 403, f"no-compliance-access user: GET {path} -> 403")
    ok(call(entry, "GET", path).status_code == 200, f"entry-only user: GET {path} -> 200")

print("me")
m = call(admin, "GET", "me").json()
ok(m["isAdmin"] is True and m["canEntry"] is True and sorted(m["stages"]) == [1, 2, 3], "admin me: IsAdmin, CanEntry, all three stages")
ok(all(m["pages"][k]["view"] for k in m["pages"]) and len(m["pages"]) == 6, "admin me: six Compliance pages all viewable")
m = call(entry, "GET", "me").json()
ok(m["isAdmin"] is False and m["canEntry"] is True and m["stages"] == [] and m["pages"]["ComplianceCertificates"]["entry"], "entry user me: CanEntry, no stages")
ok(m["pages"]["ComplianceDocumentTypes"]["view"] is False, "entry user me: no DocumentTypes page")
m = call(plain, "GET", "me").json()
ok(m["canEntry"] is False and m["isWatcher"] is False and m["isAdmin"] is False and m["stages"] == []
   and not any(v for p in m["pages"].values() for v in p.values()), "plain user me: all false")

print("document types")
r = call(admin, "POST", "document-types", json={"name": TYPE_A, "description": "d", "defaultReminderDays": 30, "requiresStateApproval": True})
ok(r.status_code == 200, f"create type -> {r.status_code}")
ta = r.json()
keys = {f["fieldKey"]: f for f in ta["fields"]}
ok(len(keys) == 10, "new type gets all ten field keys")
vis = {k for k, f in keys.items() if f["isVisible"]}
ok(vis == {0, 5, 6, 7, 8, 9}, "default visible: State, DateOfIssue, DateOfExpiry, ReminderDays, UploadDoc, Remarks")
ok(all(keys[k]["isRequired"] for k in (0, 5, 6, 7, 8)) and not keys[9]["isRequired"], "default required: all visible except Remarks")
ok(call(admin, "POST", "document-types", json={"name": TYPE_A.lower()}).status_code == 400, "duplicate name (case-insensitive) -> 400")
d = call(admin, "POST", "document-types", json={"name": TYPE_A.lower().replace("type", "TYPE")}).json()
ok("already exists" in d.get("message", ""), "duplicate message returned as { message }")
ok(call(admin, "POST", "document-types", json={"name": "  "}).status_code == 400, "blank name -> 400")
ok(call(admin, "POST", "document-types", json={"name": "CHK Neg", "defaultReminderDays": -1}).status_code == 400, "negative reminder -> 400")
rows = call(admin, "GET", "configuration").json()
row = next((x for x in rows if x["id"] == ta["id"]), None)
ok(row is not None and row["requiresState"] and not row["requiresCentral"] and row["reminderDays"] == 30, "new type appears in configuration")
r = call(admin, "PUT", f"configuration/{ta['id']}", json={"id": ta["id"], "requiresState": False, "requiresCentral": True, "requiresGovernment": True, "reminderDays": 45, "isActive": True})
ok(r.status_code == 200 and r.json()["requiresCentral"] and r.json()["reminderDays"] == 45, "PUT configuration updates flags and reminder")
ok(call(admin, "PUT", "configuration/99999", json={"reminderDays": 1}).status_code == 404, "PUT configuration unknown id -> 404")
# fix round 1: PUT configuration honours IsActive (the Configuration page's active switch)
cfg = {"id": ta["id"], "requiresState": False, "requiresCentral": True, "requiresGovernment": True, "reminderDays": 45}
r = call(admin, "PUT", f"configuration/{ta['id']}", json={**cfg, "isActive": False})
ok(r.status_code == 200 and r.json()["isActive"] is False and r.json()["requiresCentral"] and r.json()["reminderDays"] == 45,
   "PUT configuration isActive=false -> 200, inactive, flags kept")
ok(ta["id"] not in {x["id"] for x in call(entry, "GET", "document-types/active").json()}, "deactivated type gone from document-types/active")
ok(call(admin, "GET", f"document-types/{ta['id']}").json()["isActive"] is False, "type reads back inactive")
r = call(admin, "PUT", f"configuration/{ta['id']}", json={**cfg, "isActive": True})
ok(r.status_code == 200 and r.json()["isActive"] is True, "PUT configuration isActive=true reactivates")
ok(ta["id"] in {x["id"] for x in call(entry, "GET", "document-types/active").json()}, "reactivated type back in document-types/active")
# update with field changes
ta_fields = [{"fieldKey": 1, "isVisible": True, "isRequired": True, "sortOrder": 1}, {"fieldKey": 9, "isVisible": False, "isRequired": True, "sortOrder": 9}]
r = call(admin, "PUT", f"document-types/{ta['id']}", json={"name": TYPE_A2, "description": None, "defaultReminderDays": 10, "isActive": True, "fields": ta_fields})
j = r.json()
ok(r.status_code == 200 and j["name"] == TYPE_A2, "PUT type renames")
kk = {f["fieldKey"]: f for f in j["fields"]}
ok(kk[1]["isVisible"] and kk[1]["isRequired"] and not kk[9]["isVisible"] and not kk[9]["isRequired"], "PUT type updates fields; hidden field never required")
tb = call(admin, "POST", "document-types", json={"name": TYPE_B}).json()
ok(call(admin, "PUT", f"document-types/{tb['id']}", json={"name": TYPE_A2.lower()}).status_code == 400, "PUT to another type's name -> 400")
ok(call(admin, "PUT", f"document-types/{tb['id']}", json={"name": TYPE_B}).status_code == 200, "PUT keeping own name -> 200")
r = call(admin, "PATCH", f"document-types/{tb['id']}/status", json={"isActive": False})
ok(r.status_code == 200 and r.json()["isActive"] is False, "PATCH status deactivates")
act = {x["id"] for x in call(entry, "GET", "document-types/active").json()}
ok(ta["id"] in act and tb["id"] not in act, "active list has the active type only")
ok(len(call(entry, "GET", "document-types/active").json()[0]["fields"]) > 0, "active list includes field rules")
ok(call(admin, "GET", f"document-types/{ta['id']}").status_code == 200, "GET type by id")
ok(call(admin, "GET", "document-types/99999").status_code == 404, "GET unknown type -> 404")
ok(call(admin, "DELETE", f"document-types/{tb['id']}").status_code == 200, "DELETE type without certificates -> 200")
ok(call(admin, "GET", f"document-types/{tb['id']}").status_code == 404, "deleted type gone")

print("specialties")
r = call(admin, "POST", "specialties", json={"name": SPEC})
ok(r.status_code == 200, f"create specialty -> {r.status_code}")
sp = r.json()
ok(call(admin, "POST", "specialties", json={"name": SPEC.lower()}).status_code == 400, "duplicate specialty -> 400")
ok(call(admin, "PUT", f"specialties/{sp['id']}", json={"name": SPEC2, "isActive": True}).json().get("name") == SPEC2, "PUT specialty")
ok(call(admin, "PATCH", f"specialties/{sp['id']}/status", json={"isActive": False}).json()["isActive"] is False, "PATCH specialty status")
ok(sp["id"] not in {x["id"] for x in call(entry, "GET", "specialties/active").json()}, "inactive specialty hidden from active list")
ok(sp["id"] in {x["id"] for x in call(admin, "GET", "specialties").json()}, "admin list shows it")

print("settings")
orig = call(admin, "GET", "settings").json()
ok(set(orig) == {"stateApproverDesignationId", "centralApproverDesignationId", "governmentApproverDesignationId", "watcherDesignationId", "stateApproverStateIds"}, "settings shape")
dl = call(admin, "GET", "lookups/designations").json()
ok(any(x["name"] == "QA Compliance Approver" for x in dl), "lookups/designations lists designations")
appr_id = next(x["id"] for x in dl if x["name"] == "QA Compliance Approver")
states = call(entry, "GET", "lookups/states").json()
ok(len(states) > 0 and "name" in states[0], "lookups/states returns rows")
r = call(admin, "PUT", "settings", json={"stateApproverDesignationId": appr_id, "centralApproverDesignationId": None, "governmentApproverDesignationId": None, "watcherDesignationId": None, "stateApproverStateIds": [states[0]["id"]]})
ok(r.status_code == 200 and r.json()["stateApproverStateIds"] == [states[0]["id"]], "PUT settings upserts with state limit")
ok(call(admin, "GET", "settings").json()["stateApproverDesignationId"] == appr_id, "GET settings reads it back")
ok(call(admin, "PUT", "settings", json={"stateApproverDesignationId": 99999}).status_code == 400, "unknown designation -> 400")
ok(call(admin, "PUT", "settings", json={"stateApproverStateIds": [99999]}).status_code == 400, "unknown state -> 400")
# Final fix wave #6: an inactive designation cannot be an approver or the watcher. A temporary inactive designation is
# inserted in the LOCAL database for the check and removed straight after.
con = psycopg2.connect(A.db)
cur = con.cursor()
cur.execute('INSERT INTO "Designations"("Name","IsActive","CreatedAt","UpdatedAt") VALUES (%s,false,now(),now()) RETURNING "Id"', (f"CHK Inactive {RUN}",))
inactive_id = cur.fetchone()[0]
con.commit()
try:
    ok(inactive_id not in {x["id"] for x in call(admin, "GET", "lookups/designations").json()}, "inactive designation not in the lookup")
    for key in ("stateApproverDesignationId", "centralApproverDesignationId", "governmentApproverDesignationId", "watcherDesignationId"):
        r = call(admin, "PUT", "settings", json={key: inactive_id})
        ok(r.status_code == 400 and "inactive" in r.json().get("message", ""), f"inactive designation as {key} -> 400 ({r.status_code} {r.text[:100]})")
    ok(call(admin, "GET", "settings").json()["stateApproverDesignationId"] == appr_id, "refused PUTs changed nothing")
finally:
    cur.execute('DELETE FROM "Designations" WHERE "Id" = %s', (inactive_id,))
    con.commit()
    con.close()
m = call(appr, "GET", "me").json()
ok(m["stages"] == [1] and m["isWatcher"] is False, "approver user me: State stage only")
r = call(admin, "PUT", "settings", json={"stateApproverDesignationId": appr_id, "centralApproverDesignationId": appr_id, "governmentApproverDesignationId": None, "watcherDesignationId": appr_id, "stateApproverStateIds": []})
m = call(appr, "GET", "me").json()
ok(m["stages"] == [1, 2] and m["isWatcher"] is True, "same designation on two stages + watcher -> both tabs, IsWatcher")
# restore original
call(admin, "PUT", "settings", json=orig)
ok(call(admin, "GET", "settings").json() == orig, "settings restored")

print("lookups")
rg = call(entry, "GET", f"lookups/regions?stateId={states[0]['id']}").json()
ok(len(rg) > 0, "regions by state")
hq = call(entry, "GET", f"lookups/headquarters?regionId={rg[0]['id']}").json() if rg else []
ok(isinstance(hq, list), "headquarters by region")
dd = call(entry, "GET", "lookups/dealers").json()
ok(isinstance(dd, list) and len(dd) <= 30 and (not dd or {"id", "name", "code", "greenStarCode"} <= set(dd[0])), "dealers: <=30 rows with id/name/code/greenStarCode")
if dd:
    q = dd[0]["name"][:4]
    ok(len(call(entry, "GET", f"lookups/dealers?q={q}").json()) > 0, "dealers q= search")

print("cleanup")
ok(call(admin, "DELETE", f"document-types/{ta['id']}").status_code == 200, "delete CHK Type A2")

print(f"\n{len(PASSED)} checks passed, {len(FAILED)} failed")
for f in FAILED:
    print("  - " + f)
sys.exit(1 if FAILED else 0)
