"""
Compliance state-limit and edge-role check (LOCAL database only, never the live API).

    python tools/compliance-api-check/compliance_scope_check.py --base http://localhost:5131 --other-state 4

Needs TWO states locally: the first state that has a region and an HQ (normally 1, Tamil Nadu) and --other-state,
a second state with one region and one HQ of its own (the local test state "Kerala (local test)" was added for this).
Proves over HTTP:
  - "Limit State approver to states" = [first state]: the State approver lists, opens, counts, queues (approvals page
    and approver dashboard) and approves only first-state certificates and certificates with no state; the
    other-state certificate is hidden (404 - "not visible" in the status-code contract); Admin still acts on it;
    the Government approver still sees every state.
  - An empty limit means all states.
  - Region / HQ that belong to another state -> 400.
  - Admin: me.stages holds all three stages and Admin can approve at each stage.
  - "Update-only" user (Certificates View + Update, no Entry): sees the creation-side scope, cannot create, submit,
    renew or delete, has no edit right on certificates created by others, has no approval queue.
  - "Approvals page but no stage" user: me.stages empty, counts all 0, every queue 403, sees no certificate.
  - PUT configuration/{id} without isActive leaves the type's status unchanged.
Users: qa.admin, qa.cmpappr (State approver), qa.cmpgov (Government approver), qa.cmpupd ("QA Compliance Update
Only"), qa.cmpnostage ("QA Compliance Approvals No Stage"), all local-only, shared QA password (override --password).
Everything it creates (type "CHK Scope ...", its certificates, history, notifications) is removed again and the
Compliance settings are restored, so it can be re-run.
"""
import argparse
import sys
import time

import psycopg2
import requests

P = argparse.ArgumentParser()
P.add_argument("--base", default="http://localhost:5131/")
P.add_argument("--password", default="QaPass@2026#")
P.add_argument("--other-state", type=int, required=True)
P.add_argument("--db", default="host=localhost port=5432 dbname=spicone_dev user=postgres password=1234")
A = P.parse_args()
if "localhost" not in A.base and "127.0.0.1" not in A.base:
    sys.exit("Refusing to run against a non-local API.")
if "host=localhost" not in A.db:
    sys.exit("Refusing to clean up a non-local database.")
BASE = A.base.rstrip("/") + "/api/Compliance/"
PREFIX = "CHK Scope"
PASSED, FAILED = [], []
P_STATE, P_CENTRAL, P_GOV, APPROVED = 1, 2, 3, 4
STATE, CENTRAL, GOV = 1, 2, 3


def ok(cond, msg):
    (PASSED if cond else FAILED).append(msg)
    print(("  ok    " if cond else "  FAIL  ") + msg)
    return cond


def login(user):
    r = requests.post(A.base.rstrip("/") + "/api/Authentication/login", json={"userName": user, "password": A.password}, timeout=30)
    if r.status_code != 200:
        sys.exit(f"login {user} failed: {r.status_code} {r.text[:150]}")
    t = r.json().get("token") or r.json().get("Token")
    s = requests.Session()
    s.headers["Authorization"] = "Bearer " + (t[7:] if t.lower().startswith("bearer ") else t)
    return s


def call(s, method, path, **kw):
    return s.request(method, BASE + path, timeout=120, **kw)


def ids(s, path):
    return {x["id"] for x in call(s, "GET", path).json()["items"]}


def queue_ids(s, stage):
    return ids(s, f"approvals?stage={stage}&bucket=pending&pageSize=100")


def fields(required, optional=()):
    return [{"fieldKey": k, "isVisible": k in required or k in optional, "isRequired": k in required, "sortOrder": k}
            for k in range(10)]


admin, appr, gov, upd, nostage = (login(u) for u in ("qa.admin", "qa.cmpappr", "qa.cmpgov", "qa.cmpupd", "qa.cmpnostage"))
orig_settings = call(admin, "GET", "settings").json()


def cleanup():
    print("cleanup")
    call(admin, "PUT", "settings", json=orig_settings)
    con = psycopg2.connect(A.db)
    cur = con.cursor()
    cur.execute('SELECT "Id" FROM "ComplianceDocumentTypes" WHERE "Name" LIKE %s', (PREFIX + "%",))
    tids = [r[0] for r in cur.fetchall()]
    cur.execute('SELECT "Id" FROM "ComplianceCertificates" WHERE "DocumentTypeId" = ANY(%s)', (tids,))
    cids = [r[0] for r in cur.fetchall()]
    for t in ("ComplianceNotifications", "ComplianceCertificateHistories", "ComplianceCertificateFiles"):
        cur.execute(f'DELETE FROM "{t}" WHERE "CertificateId" = ANY(%s)', (cids,))
    cur.execute('DELETE FROM "ComplianceCertificates" WHERE "Id" = ANY(%s)', (cids,))
    cur.execute('DELETE FROM "ComplianceDocumentTypeFields" WHERE "DocumentTypeId" = ANY(%s)', (tids,))
    cur.execute('DELETE FROM "ComplianceDocumentTypes" WHERE "Id" = ANY(%s)', (tids,))
    con.commit()
    con.close()
    ok(call(admin, "GET", "settings").json() == orig_settings, f"settings restored; removed {len(cids)} certificates, {len(tids)} types")


try:
    cleanup()
    PASSED.clear()
    dl = {x["name"]: x["id"] for x in call(admin, "GET", "lookups/designations").json()}
    appr_d, gov_d = dl["QA Compliance Approver"], dl["QA Compliance Gov Approver"]

    # first state with a region and an HQ, and the other state's own region and HQ
    s1 = r1 = h1 = None
    for st in call(admin, "GET", "lookups/states").json():
        if st["id"] == A.other_state:
            continue
        for rg in call(admin, "GET", f"lookups/regions?stateId={st['id']}").json():
            hq = call(admin, "GET", f"lookups/headquarters?regionId={rg['id']}").json()
            if hq:
                s1, r1, h1 = st["id"], rg["id"], hq[0]["id"]
                break
        if s1:
            break
    s2 = A.other_state
    r2 = call(admin, "GET", f"lookups/regions?stateId={s2}").json()[0]["id"]
    h2 = call(admin, "GET", f"lookups/headquarters?regionId={r2}").json()[0]["id"]
    print(f"states: first {s1} (region {r1}, HQ {h1}); other {s2} (region {r2}, HQ {h2})")

    # State = Approver only (Central off, so its visibility comes from the State stage alone), Government = Gov
    base = {"stateApproverDesignationId": appr_d, "centralApproverDesignationId": None,
            "governmentApproverDesignationId": gov_d, "watcherDesignationId": orig_settings.get("watcherDesignationId")}
    ok(call(admin, "PUT", "settings", json=dict(base, stateApproverStateIds=[s1])).status_code == 200,
       f"settings: State approver limited to state {s1}")

    # type: State + Government approval; State, Region, HQ visible (optional), nothing else required
    t = call(admin, "POST", "document-types", json={"name": f"{PREFIX} {int(time.time())}", "defaultReminderDays": 30,
                                                     "requiresStateApproval": True, "requiresGovernmentApproval": True,
                                                     "fields": fields(set(), {0, 1, 2, 5, 6, 7})})
    ok(t.status_code == 200, "type with State + Government approval created")
    tid = t.json()["id"]

    print("configuration PUT without isActive")
    row = next(x for x in call(admin, "GET", "configuration").json() if x["id"] == tid)
    r = call(admin, "PUT", f"configuration/{tid}", json={"requiresState": True, "requiresCentral": False,
                                                         "requiresGovernment": True, "reminderDays": 31})
    ok(r.status_code == 200 and r.json()["isActive"] is True and r.json()["reminderDays"] == 31,
       "PUT configuration without isActive -> 200, type stays active")
    r = call(admin, "PUT", f"configuration/{tid}", json=dict(row, isActive=False))
    ok(r.status_code == 200 and r.json()["isActive"] is False, "PUT configuration isActive=false -> deactivated")
    r = call(admin, "PUT", f"configuration/{tid}", json=dict(row, reminderDays=30))
    ok(r.status_code == 200 and r.json()["isActive"] is True, "PUT configuration with isActive=true (full row) -> active again")

    def make(state=None, region=None, hq=None, submit=True):
        body = {"documentTypeId": tid, "stateId": state, "regionId": region, "headquarterId": hq,
                "dateOfIssue": "2026-01-01", "dateOfExpiry": "2027-12-31", "reminderDays": 30, "submit": submit}
        return call(admin, "POST", "certificates", json=body)

    print("cross-state region / HQ")
    ok(make(s1, r2, None).status_code == 400, "state 1 + other state's region -> 400")
    ok(make(s1, None, h2).status_code == 400, "state 1 + other state's HQ (no region) -> 400")
    ok(make(s2, r2, h1).status_code == 400, "other state's region + state 1's HQ -> 400")
    ok(make(None, r2, h1).status_code == 400, "no state, region and HQ of different states -> 400")
    r = make(s2, r2, h2)
    ok(r.status_code == 200, "other state + its own region + HQ -> 200")

    a_id = make(s1, r1, h1).json()["id"]
    b_id = r.json()["id"]
    c_id = make().json()["id"]  # no state
    ok(all(call(admin, "GET", f"certificates/{i}").json()["status"] == P_STATE for i in (a_id, b_id, c_id)),
       "three certificates pending at State (state 1, other state, no state)")

    print(f"State approver limited to state {s1}")
    me = call(appr, "GET", "me").json()
    ok(me["stages"] == [STATE], f"approver me.stages == [State] ({me['stages']})")
    lst = ids(appr, "certificates?pageSize=100&typeId=%d" % tid)
    ok(a_id in lst and c_id in lst and b_id not in lst, "list: state-1 and no-state certificates, not the other state's")
    ok(call(appr, "GET", f"certificates/{a_id}").status_code == 200, "details of the state-1 certificate -> 200")
    ok(call(appr, "GET", f"certificates/{b_id}").status_code == 404, "details of the other state's certificate -> 404 (not visible)")
    q = queue_ids(appr, STATE)
    ok(a_id in q and c_id in q and b_id not in q, "approvals State queue: state-1 + no-state only")
    queue_total = call(appr, "GET", "approvals?stage=1&bucket=pending&pageSize=1").json()["total"]
    counts = call(appr, "GET", "approvals/counts").json()
    ok(counts["state"] == queue_total, f"approvals/counts State ({counts['state']}) == queue total ({queue_total})")
    dash = call(appr, "GET", "dashboard?view=approver").json()
    card = next(c["value"] for c in dash["cards"] if c["key"] == "pendingState")
    dq = {x["certificateId"] for x in dash["queue"]}
    ok(card == queue_total, f"approver dashboard 'Pending with me - State' ({card}) == queue total")
    ok(a_id in dq and c_id in dq and b_id not in dq, "approver dashboard queue: no other-state certificate")
    r = call(appr, "POST", f"approvals/{b_id}/approve", json={"stage": STATE, "comments": "x"})
    ok(r.status_code in (403, 404), f"approve the other state's certificate -> {r.status_code} (refused)")
    r = call(appr, "POST", f"approvals/{b_id}/reject", json={"stage": STATE, "comments": "x"})
    ok(r.status_code in (403, 404), f"reject the other state's certificate -> {r.status_code} (refused)")
    ok(call(admin, "GET", f"certificates/{b_id}").json()["status"] == P_STATE, "other state's certificate still pending at State")
    ok(call(appr, "POST", f"approvals/{a_id}/approve", json={"stage": STATE, "comments": "scope ok"}).status_code == 200,
       "approve the state-1 certificate -> 200")
    ok(call(appr, "POST", f"approvals/{c_id}/approve", json={"stage": STATE}).status_code == 200,
       "approve the no-state certificate -> 200")
    ok(b_id in queue_ids(admin, STATE), "Admin's State queue still lists the other state's certificate")
    ok(call(admin, "POST", f"approvals/{b_id}/approve", json={"stage": STATE, "comments": "admin"}).status_code == 200,
       "Admin approves the other state's certificate at State -> 200")
    g = queue_ids(gov, GOV)
    ok({a_id, b_id, c_id} <= g, "Government approver (not state-limited) sees all three at Government")

    # 403 branch: certificate visible to the approver another way (here: passed through State before the limit)
    print("empty limit = all states")
    ok(call(admin, "PUT", "settings", json=dict(base, stateApproverStateIds=[])).status_code == 200, "limit emptied")
    d_id = make(s2, r2, h2).json()["id"]
    q = queue_ids(appr, STATE)
    ok(d_id in q, "other-state certificate now in the State approver's queue")
    ok(b_id in ids(appr, "certificates?pageSize=100&typeId=%d" % tid), "earlier other-state certificate now listed")
    ok(call(appr, "POST", f"approvals/{d_id}/approve", json={"stage": STATE}).status_code == 200,
       "approve an other-state certificate with an empty limit -> 200")
    ok(call(admin, "PUT", "settings", json=dict(base, stateApproverStateIds=[s1])).status_code == 200, "limit back to state 1")
    ok(d_id not in ids(appr, "certificates?pageSize=100&typeId=%d" % tid),
       "limit back: the State-approved other-state certificate is hidden again")

    print("Admin: every stage")
    me = call(admin, "GET", "me").json()
    ok(me["isAdmin"] and sorted(me["stages"]) == [STATE, CENTRAL, GOV], f"admin me.stages == all three ({me['stages']})")
    call(admin, "PUT", "settings", json=dict(base, centralApproverDesignationId=appr_d, stateApproverStateIds=[]))
    ok(call(admin, "PUT", f"configuration/{tid}", json={"requiresState": True, "requiresCentral": True,
                                                        "requiresGovernment": True, "reminderDays": 30}).status_code == 200,
       "type now needs all three stages")
    e_id = make(s1, r1, h1).json()["id"]
    for st, nxt in ((STATE, P_CENTRAL), (CENTRAL, P_GOV), (GOV, APPROVED)):
        r = call(admin, "POST", f"approvals/{e_id}/approve", json={"stage": st, "comments": "admin", "checkList": "ok", "feeReceiptNo": "F1"})
        ok(r.status_code == 200 and call(admin, "GET", f"certificates/{e_id}").json()["status"] == nxt,
           f"Admin approves at stage {st} -> status {nxt}")

    print("State limit when the approver also holds Central")
    call(admin, "PUT", "settings", json=dict(base, centralApproverDesignationId=appr_d, stateApproverStateIds=[s1]))
    f_id = make(s2, r2, h2).json()["id"]
    ok(f_id not in queue_ids(appr, STATE), "other-state certificate pending at State: not in the (State + Central) approver's queue")
    ok(call(admin, "POST", f"approvals/{f_id}/approve", json={"stage": STATE}).status_code == 200, "Admin approves it at State")
    ok(f_id in queue_ids(appr, CENTRAL), "now pending at Central: in the approver's Central queue (Central is never state-limited)")
    r = call(appr, "POST", f"approvals/{f_id}/approve", json={"stage": STATE})
    ok(r.status_code == 403, f"State-stage action on that visible other-state certificate -> {r.status_code} (403: outside the limit)")
    ok(call(appr, "POST", f"approvals/{f_id}/approve", json={"stage": CENTRAL}).status_code == 200, "Central approval of it -> 200")

    print("Update-only user (Certificates View + Update, no Entry)")
    me = call(upd, "GET", "me").json()
    pc = me["pages"].get("ComplianceCertificates", {})
    ok(not me["canEntry"] and me["stages"] == [] and pc.get("update") and not pc.get("entry"),
       f"me: canEntry false, Update true, no stage ({pc})")
    ok(call(upd, "POST", "certificates", json={"documentTypeId": tid, "stateId": s1}).status_code == 403, "create -> 403")
    lst = ids(upd, "certificates?pageSize=100&typeId=%d" % tid)
    ok(a_id in lst and c_id in lst and e_id in lst and b_id not in lst and d_id not in lst,
       "list: creation-side scope (own state + no state), not the other state's")
    rows = call(upd, "GET", "certificates?pageSize=100&typeId=%d" % tid).json()["items"]
    ok(all(not (x["canEdit"] or x["canDelete"] or x["canRenew"]) for x in rows), "no Edit / Delete / Renew flags on others' certificates")
    ok(call(upd, "POST", f"certificates/{e_id}/renew", json={}).status_code == 403, "renew -> 403")
    ok(call(upd, "GET", "approvals?stage=1").status_code == 403, "approvals queue -> 403")
    ok(call(upd, "GET", "dashboard").status_code in (200, 403), f"dashboard -> {call(upd, 'GET', 'dashboard').status_code}")

    print("Approvals page but no stage")
    me = call(nostage, "GET", "me").json()
    ok(me["stages"] == [] and not me["isWatcher"] and me["pages"].get("ComplianceApprovals", {}).get("view"),
       "me: Approvals View, no stage, not watcher")
    c = call(nostage, "GET", "approvals/counts")
    ok(c.status_code == 200 and c.json() == {"state": 0, "central": 0, "government": 0}, f"counts -> {c.status_code} {c.text}")
    ok(all(call(nostage, "GET", f"approvals?stage={s}").status_code == 403 for s in (1, 2, 3)), "every stage queue -> 403")
    ok(call(nostage, "GET", "certificates?pageSize=100").json()["total"] == 0, "certificate list is empty")
    ok(call(nostage, "POST", f"approvals/{a_id}/approve", json={"stage": GOV}).status_code == 403, "approve -> 403")
    ok(call(nostage, "GET", "dashboard").status_code == 403, "dashboard (no Dashboard View) -> 403")
finally:
    cleanup()

print(f"\n{len(PASSED)} checks passed, {len(FAILED)} failed")
for f in FAILED:
    print("  FAILED: " + f)
sys.exit(1 if FAILED else 0)
