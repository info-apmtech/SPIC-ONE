"""
Compliance dashboard + reports check (LOCAL database only, never the live API).

    python tools/compliance-api-check/compliance_insights_check.py --base http://localhost:5131

Inserts a small known data set straight into the LOCAL spicone_dev database (so dates and states are exact), then
asserts the dashboard for every view and every report, who may see what, and the 403/400 cases. Numbers are compared
as the difference before/after the insert, so the run does not depend on what else is in the tables; lists that are
capped or ordered by time (attention, recent activity) and the validity filter are read with the run's own type A
filter, so other certificates (e.g. the demo seed) cannot push the run's rows out or ahead.
Users: qa.admin (Admin), qa.cmpentry (Entry, state 1, creator), qa.cmpappr (State approver), qa.cmpgov (Government
approver), qa.cmpwatch (watcher), qa.mo (no Compliance permission). Designations 10-13 carry ComplianceReports.View.
Everything it creates (types prefixed "CHK Ins", certificates, history, notifications) is removed again and the
Compliance settings are restored, so it can be re-run.

Data set (state 1; today = the India date):
  type A (State + Government approval), type B (no approval)
  1  A approved current, expiry today-10, reminder 30        -> Expired        (entry)
  2  A approved current, expiry today+5,  reminder 30        -> Expiring soon  (entry; submitted -20d, State +2d, Gov +5d)
  3  A approved current RENEWAL of 5, expiry today+100       -> Valid          (entry; issue today-400)
  4  A approved current, expiry today+40, reminder 30        -> Valid          (entry)
  5  A approved, superseded (not current), expiry today-50  (entry)
  6  A PendingState renewal of 4, submitted -3d              (entry)
  7  A PendingGovernment, State approved by appr, submitted -10d (entry)
  8  A Rejected at Government, reason "bad"                  (entry)
  9  A Draft                                                  (entry)
  10 B approved current, expiry today+200, reminder 10 -> Valid (admin; submitted -7d, no approval)
  11 A approved current, no expiry                            (entry)
  12 A Rejected at State by appr                              (entry)
  13 B PendingState, submitted -6d                            (entry)
"""
import argparse
import datetime as dt
import sys
import uuid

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
PREFIX = "CHK Ins"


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


def call(s, path, method="GET", **kw):
    return s.request(method, BASE + path, timeout=120, **kw)


ST = dict(Draft=0, PendingState=1, PendingCentral=2, PendingGovernment=3, Approved=4, Rejected=5)
V = dict(NA=0, Valid=1, Soon=2, Expired=3)
STATE, CENTRAL, GOV = 1, 2, 3
H = dict(Created=0, Edited=1, Submitted=2, Approved=3, Rejected=4, Resubmitted=5, Completed=6, RenewalStarted=7)
IST_NOW = (dt.datetime.now(dt.timezone.utc) + dt.timedelta(hours=5, minutes=30)).replace(tzinfo=None)
TODAY = IST_NOW.date()
NOW = IST_NOW.replace(microsecond=0)


def day(n):
    return dt.datetime.combine(TODAY + dt.timedelta(days=n), dt.time())


admin, entry, appr, gov, watch, plain = (login(u) for u in ("qa.admin", "qa.cmpentry", "qa.cmpappr", "qa.cmpgov", "qa.cmpwatch", "qa.mo"))
orig_settings = call(admin, "settings").json()


def fields(visible_required, visible_optional=()):
    return [{"fieldKey": k, "isVisible": k in visible_required or k in visible_optional,
             "isRequired": k in visible_required, "sortOrder": k} for k in range(10)]


def cleanup():
    print("cleanup")
    call(admin, "settings", "PUT", json=orig_settings)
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
    if not any(v for v in orig_settings.values()):
        cur.execute('DELETE FROM "ComplianceSettingStates" WHERE "SettingId" = 1')
        cur.execute('DELETE FROM "ComplianceSettings" WHERE "Id" = 1')
    con.commit()
    con.close()
    ok(call(admin, "settings").json() == orig_settings, f"settings restored; removed {len(cids)} certificates, {len(tids)} types")


def cards(d):
    return {c["key"]: c["value"] for c in d["cards"]}


def dash(s, view=None, extra=""):
    q = ("view=" + view if view else "") + extra
    return call(s, "dashboard" + ("?" + q if q else ""))


def ids(report):
    return {r["id"] for r in report["rows"]}


def month_counts(d):
    return {(m["year"], m["month"]): m["count"] for m in d["expiryByMonth"]}


try:
    cleanup()
    PASSED.clear()

    print("setup")
    dl = {x["name"]: x["id"] for x in call(admin, "lookups/designations").json()}
    settings = {"stateApproverDesignationId": dl["QA Compliance Approver"], "centralApproverDesignationId": None,
                "governmentApproverDesignationId": dl["QA Compliance Gov Approver"],
                "watcherDesignationId": dl["QA Compliance Watcher"], "stateApproverStateIds": []}
    ok(call(admin, "settings", "PUT", json=settings).status_code == 200, "settings: State, Government and watcher designations set")
    ta = call(admin, "document-types", "POST", json={"name": f"{PREFIX} A", "defaultReminderDays": 30, "requiresStateApproval": True,
                                                       "requiresGovernmentApproval": True, "fields": fields({0, 5, 6}, {1, 2, 3, 4, 7, 8, 9})}).json()["id"]
    tb = call(admin, "document-types", "POST", json={"name": f"{PREFIX} B", "defaultReminderDays": 10, "fields": fields({0, 5, 6}, {9})}).json()["id"]

    con = psycopg2.connect(A.db)
    cur = con.cursor()

    def uid(name):
        cur.execute('SELECT "Id" FROM "AppUsers" WHERE "UserName" = %s', (name,))
        return cur.fetchone()[0]

    U = {n: uid(n) for n in ("qa.admin", "qa.cmpentry", "qa.cmpappr", "qa.cmpgov")}
    cur.execute('SELECT "StateId" FROM "Employeelogins" WHERE "UserId" = %s', (U["qa.cmpentry"],))
    sid = cur.fetchone()[0]

    before = {n: dash(s, v).json() for n, s, v in (("admin", admin, "management"), ("watch", watch, "management"), ("entry", entry, "creator"),
                                                   ("appr", appr, "approver"), ("gov", gov, "approver"), ("adminA", admin, "approver"))}

    C = {}

    def cert(n, type_id, status, creator="qa.cmpentry", current=True, expiry=None, reminder=30, issue=None, submitted=None,
             group=None, version=1, renewal_of=None, rejected_stage=None, reason=None, state_at=None, state_by=None, gov_at=None, req=(True, False, True)):
        g = group or str(uuid.uuid4())
        cur.execute('''INSERT INTO "ComplianceCertificates"
            ("CertificateGroupId","VersionNo","PreviousVersionId","IsRenewal","IsCurrent","DocumentTypeId","StateId","DateOfIssue","DateOfExpiry",
             "ReminderDays","Status","ReqState","ReqCentral","ReqGovernment","SubmittedAt","StateApprovedByUserId","StateApprovedAt","GovernmentApprovedAt",
             "RejectedStage","RejectionReason","CreatedByUserId","CreatedByName","CreatedAt","UpdatedAt")
            VALUES (%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s) RETURNING "Id"''',
                    (g, version, C.get(renewal_of), renewal_of is not None, current, type_id, sid, issue, expiry, reminder, status,
                     *req, submitted, state_by, state_at, gov_at, rejected_stage, reason, U[creator], creator, NOW, NOW))
        C[n] = cur.fetchone()[0]
        C[f"g{n}"] = g

    def hist(n, action, by, at, stage=None, comments=None):
        cur.execute('INSERT INTO "ComplianceCertificateHistories"("CertificateId","Action","Stage","Comments","ByUserId","ByName","At") VALUES (%s,%s,%s,%s,%s,%s,%s)',
                    (C[n], action, stage, comments, U[by], by, at))

    cert(1, ta, ST["Approved"], expiry=day(-10), issue=day(-30))
    cert(2, ta, ST["Approved"], expiry=day(5), issue=day(-30), submitted=NOW - dt.timedelta(days=20),
         state_at=NOW - dt.timedelta(days=18), gov_at=NOW - dt.timedelta(days=15))
    cert(5, ta, ST["Approved"], current=False, expiry=day(-50), issue=day(-30))
    cert(3, ta, ST["Approved"], expiry=day(100), issue=day(-400), group=C["g5"], version=2, renewal_of=5)
    cert(4, ta, ST["Approved"], expiry=day(40), issue=day(-30))
    cert(6, ta, ST["PendingState"], current=False, issue=day(-30), submitted=NOW - dt.timedelta(days=3), group=C["g4"], version=2, renewal_of=4)
    cert(7, ta, ST["PendingGovernment"], issue=day(-30), submitted=NOW - dt.timedelta(days=10), state_at=NOW - dt.timedelta(hours=1), state_by="qa.cmpappr")
    cert(8, ta, ST["Rejected"], issue=day(-30), rejected_stage=GOV, reason="bad", submitted=NOW - dt.timedelta(days=9))
    cert(9, ta, ST["Draft"], issue=day(-30))
    cert(10, tb, ST["Approved"], creator="qa.admin", expiry=day(200), reminder=10, issue=day(-30), submitted=NOW - dt.timedelta(days=7), req=(False, False, False))
    cert(11, ta, ST["Approved"], expiry=None)
    cert(12, ta, ST["Rejected"], issue=day(-30), rejected_stage=STATE, reason="no good", submitted=NOW - dt.timedelta(days=8))
    cert(13, tb, ST["PendingState"], issue=day(-30), submitted=NOW - dt.timedelta(days=6), req=(True, False, False))
    hist(6, H["Submitted"], "qa.cmpentry", NOW - dt.timedelta(days=3), STATE)
    hist(7, H["Submitted"], "qa.cmpentry", NOW - dt.timedelta(days=10), STATE)
    hist(7, H["Approved"], "qa.cmpappr", NOW - dt.timedelta(hours=1), STATE, "ok")
    hist(12, H["Rejected"], "qa.cmpappr", NOW - dt.timedelta(hours=2), STATE, "no good")
    hist(8, H["Rejected"], "qa.cmpgov", NOW - dt.timedelta(hours=3), GOV, "bad")
    hist(2, H["Completed"], "qa.cmpgov", NOW - dt.timedelta(days=15), GOV)
    con.commit()
    ok(len(C) == 26, "13 certificates inserted")

    def delta(name, view_s, view, key):
        return cards(dash(view_s, view).json())[key] - cards(before[name])[key]

    print("view entitlement")
    d = dash(admin).json()
    ok(d["view"] == "management" and d["availableViews"] == ["management", "approver", "creator"], f"admin default view management, all three available ({d['availableViews']})")
    ok(dash(watch).json()["view"] == "management" and dash(watch).json()["availableViews"] == ["management"], "watcher: management only")
    ok(dash(entry).json()["view"] == "creator" and dash(entry).json()["availableViews"] == ["creator"], "creator: creator view only")
    ok(dash(appr).json()["view"] == "approver" and dash(appr).json()["availableViews"] == ["approver"], "State approver: approver view only")
    ok(dash(gov).json()["view"] == "approver", "Government approver: approver view")
    ok(dash(watch, "creator").status_code == 403 and dash(watch, "approver").status_code == 403, "watcher asking for creator / approver -> 403")
    ok(dash(entry, "management").status_code == 403 and dash(entry, "approver").status_code == 403, "creator asking for management / approver -> 403")
    ok(dash(appr, "management").status_code == 403 and dash(appr, "creator").status_code == 403, "approver asking for management / creator -> 403")
    ok(dash(admin, "nonsense").status_code == 403, "unknown view -> 403")
    ok(dash(plain).status_code == 403 and dash(plain, "creator").status_code == 403, "no-compliance user: dashboard -> 403")
    ok(dash(admin, "MANAGEMENT").status_code == 200, "view name is case-insensitive")

    print("management dashboard (admin and watcher see the same)")
    for name, s in (("admin", admin), ("watch", watch)):
        d = dash(s, "management").json()
        ok(d["view"] == "management", f"{name}: view echoed")
        got = {k: cards(d)[k] - cards(before[name])[k] for k in ("total", "valid", "expiringSoon", "expired", "pending")}
        ok(got == {"total": 6, "valid": 3, "expiringSoon": 1, "expired": 1, "pending": 3}, f"{name}: cards total 6 / valid 3 / soon 1 / expired 1 / pending 3 -> {got}")
        h, h0 = d["health"], before[name]["health"]
        ok((h["valid"] - h0["valid"], h["expiringSoon"] - h0["expiringSoon"], h["expired"] - h0["expired"], h["pending"] - h0["pending"]) == (3, 1, 1, 3),
           f"{name}: health donut 3 / 1 / 1 / 3")
    d, d0 = dash(admin, "management").json(), before["admin"]
    stages = {x["stage"]: x["count"] for x in d["pendingByStage"]}
    stages0 = {x["stage"]: x["count"] for x in d0["pendingByStage"]}
    ok(sorted(stages) == [1, 2, 3] and (stages[1] - stages0[1], stages[2] - stages0[2], stages[3] - stages0[3]) == (2, 0, 1), "pending by stage State 2 / Central 0 / Government 1")
    pt = {x["name"]: x["count"] for x in d["pendingByType"]}
    ok(pt.get(f"{PREFIX} A") == 2 and pt.get(f"{PREFIX} B") == 1, f"pending by type A 2 / B 1 ({pt})")
    sw = next(x for x in d["stateWise"] if x["stateId"] == sid)
    sw0 = next((x for x in d0["stateWise"] if x["stateId"] == sid), dict(valid=0, expiringSoon=0, expired=0, pending=0))
    ok((sw["valid"] - sw0["valid"], sw["expiringSoon"] - sw0["expiringSoon"], sw["expired"] - sw0["expired"], sw["pending"] - sw0["pending"]) == (3, 1, 1, 3),
       "state-wise row for the state: 3 / 1 / 1 / 3")
    ok(len(d["expiryByMonth"]) == 6 and d["expiryByMonth"][0]["year"] == TODAY.year and d["expiryByMonth"][0]["month"] == TODAY.month, "expiry-by-month: 6 months from the current India month")
    exp = {}
    for off in (5, 100, 40, 200):  # current approved expiring from today on: certificates 2, 3, 4, 10 (1 expired earlier)
        x = TODAY + dt.timedelta(days=off)
        exp[(x.year, x.month)] = exp.get((x.year, x.month), 0) + 1
    m0 = month_counts(d0)
    got = {k: v - m0.get(k, 0) for k, v in month_counts(d).items()}
    ok(all(got[k] == exp.get(k, 0) for k in got), f"expiry-by-month counts match the data set {got}")
    da = dash(admin, "management", f"&typeId={ta}").json()   # the run's own type: only this data set
    att = [(a["certificateId"], a["kind"]) for a in da["attention"]]
    ok(att == [(C[1], "Expired"), (C[2], "ExpiringSoon")], f"attention (admin): expired first, then expiring soon, no rejected (not admin's) {att}")
    ok(d["queue"] == [] and len(d["attention"]) <= 10, "management view: empty queue, attention capped at 10")
    acts = [(a["certificateId"], a["action"]) for a in da["recentActivity"]]
    ok(acts[:3] == [(C[7], H["Approved"]), (C[12], H["Rejected"]), (C[8], H["Rejected"])], f"recent activity newest first {acts[:3]}")
    f = dash(admin, "management", f"&typeId={tb}").json()
    ok((cards(f)["total"], cards(f)["valid"], cards(f)["pending"]) == (1, 1, 1), "type filter B: total 1 / valid 1 / pending 1")
    f = dash(admin, "management", f"&typeId={ta}&validity={V['Expired']}").json()
    got = {k: cards(f)[k] for k in ("total", "valid", "expiringSoon", "expired", "pending")}
    ok(got == {"total": 1, "valid": 0, "expiringSoon": 0, "expired": 1, "pending": 2}, f"validity=Expired filter (type A) narrows the validity cards only {got}")
    ok([a["certificateId"] for a in f["attention"]] == [C[1]] and sum(m["count"] for m in f["expiryByMonth"]) == 0,
       "validity=Expired: attention holds only the expired one; month series (from today) has none of it")
    f = dash(admin, "management", "&stateId=999999").json()
    ok(all(c["value"] == 0 for c in f["cards"]) and f["stateWise"] == [], "state filter with no certificates: all zero")
    f = dash(admin, "management", f"&stateId={sid}&typeId={ta}").json()
    ok(cards(f)["expired"] == 1 and cards(f)["expiringSoon"] == 1, "state + type filter keeps the right rows")

    print("creator dashboard (qa.cmpentry: only certificates it created)")
    d = dash(entry, "creator").json()
    got = {k: cards(d)[k] - cards(before["entry"])[k] for k in ("total", "valid", "expiringSoon", "expired", "pending", "rejected")}
    ok(got == {"total": 5, "valid": 2, "expiringSoon": 1, "expired": 1, "pending": 3, "rejected": 2}, f"creator cards 5 / 2 / 1 / 1 / 3 / rejected 2 -> {got}")
    ok(cards(d).keys() >= {"total", "rejected"} and d["cards"][0]["label"] == "My certificates", "first card is 'My certificates'")
    dc = dash(entry, "creator", f"&typeId={ta}").json()   # the run's own type: only this data set
    att = [(a["certificateId"], a["kind"], a["canRenew"]) for a in dc["attention"]]
    ok([a[:2] for a in att] == [(C[1], "Expired"), (C[2], "ExpiringSoon"), (C[8], "Rejected"), (C[12], "Rejected")]
       or [a[:2] for a in att] == [(C[1], "Expired"), (C[2], "ExpiringSoon"), (C[12], "Rejected"), (C[8], "Rejected")], f"attention (creator): expired, soon, then rejected {att}")
    ok([a[2] for a in att[:2]] == [True, True] and not any(a[2] for a in att[2:]), "renew offered on expired / expiring, not on rejected")
    rej = next(a for a in dc["attention"] if a["certificateId"] == C[8])
    ok(rej["rejectionReason"] == "bad", "rejected attention item carries the reason")
    ok(month_counts(d)[(TODAY.year, TODAY.month)] - month_counts(before["entry"])[(TODAY.year, TODAY.month)] == sum(1 for off in (5, 100, 40) if (TODAY + dt.timedelta(days=off)).month == TODAY.month and (TODAY + dt.timedelta(days=off)).year == TODAY.year),
       "creator expiry-by-month excludes the admin's certificate")
    ok(d["pendingByStage"] == [] and d["stateWise"] == [] and d["queue"] == [], "creator view: no stage funnel, state table or queue")
    ok(dc["recentActivity"][0]["certificateId"] == C[7], "creator recent activity newest first")

    print("approver dashboards")
    d = dash(appr, "approver").json()
    c, c0 = cards(d), cards(before["appr"])
    ok(set(c) == {"pendingState", "approvedThisMonth", "rejectedThisMonth", "oldestPendingDays"}, f"State approver cards only for the held stage: {sorted(c)}")
    ok((c["pendingState"] - c0["pendingState"], c["approvedThisMonth"] - c0["approvedThisMonth"], c["rejectedThisMonth"] - c0["rejectedThisMonth"]) == (2, 1, 1),
       "pending with me 2 / approved this month 1 / rejected this month 1")
    ok(c["oldestPendingDays"] >= 6, f"oldest pending is at least 6 days ({c['oldestPendingDays']})")
    q = [(x["certificateId"], x["ageDays"], x["stage"]) for x in d["queue"] if x["certificateId"] in C.values()]
    ok(q == [(C[13], 6, STATE), (C[6], 3, STATE)], f"queue oldest first with age in days {q}")
    ok(all(x["documentTypeName"] and x["stateName"] for x in d["queue"] if x["certificateId"] in C.values()), "queue rows carry type and state names")
    pt = {x["name"]: x["count"] for x in d["pendingByType"]}
    ok(pt.get(f"{PREFIX} A") == 1 and pt.get(f"{PREFIX} B") == 1, f"approver pending by type A 1 / B 1 ({pt})")
    dr = dash(appr, "approver", f"&typeId={ta}").json()   # the run's own type: only this data set
    ok([(a["certificateId"], a["action"]) for a in dr["recentActivity"]][:2] == [(C[7], H["Approved"]), (C[12], H["Rejected"])]
       and all(a["certificateId"] in (C[7], C[12]) for a in dr["recentActivity"]), "approver recent decisions: only mine, newest first")
    ok(d["attention"] == [] and d["expiryByMonth"] == [] and d["stateWise"] == [], "approver view: no attention list, month series or state table")
    d = dash(gov, "approver").json()
    c, c0 = cards(d), cards(before["gov"])
    ok("pendingState" not in c and c["pendingGovernment"] - c0["pendingGovernment"] == 1, "Government approver: pending with me 1, no State card")
    ok(c["rejectedThisMonth"] - c0["rejectedThisMonth"] == 1 and c["approvedThisMonth"] == c0["approvedThisMonth"], "Government approver: rejected this month 1")
    q = [(x["certificateId"], x["stage"]) for x in d["queue"] if x["certificateId"] in C.values()]
    ok(q == [(C[7], GOV)], f"Government queue holds only the certificate pending at Government {q}")
    d = dash(admin, "approver").json()
    q = [x["certificateId"] for x in d["queue"] if x["certificateId"] in C.values()]
    ok(q == [C[7], C[13], C[6]], f"admin approver queue holds every stage, oldest first {q}")

    print("reports: access and bad input")
    for path in ("register", "expiry", "turnaround", "renewals"):
        ok(call(plain, "reports/" + path).status_code == 403, f"no-compliance user: reports/{path} -> 403")
    ok(call(admin, "reports/expiry?window=45").status_code == 400, "window=45 -> 400")
    ok(call(admin, "reports/register?versions=x").status_code == 400, "versions=x -> 400")
    ok(call(admin, "reports/register?dateFrom=2026-12-10&dateTo=2026-12-01").status_code == 400, "end before start -> 400")
    ok(call(admin, "reports/register?dateBasis=birthday").status_code == 400, "unknown date basis -> 400")

    print("reports: register")
    r = call(entry, f"reports/register?typeId={ta}").json()
    ok(ids(r) == {C[n] for n in (1, 2, 3, 4, 6, 7, 8, 11, 12)}, "register (latest): no draft, no replaced version")
    ok(r["total"] == len(r["rows"]) and not r["truncated"], "register total matches the rows")
    t = r["totals"]
    ok((t["valid"], t["expiringSoon"], t["expired"], t["pending"], t["rejected"]) == (2, 1, 1, 2, 2), f"register totals {t}")
    row = next(x for x in r["rows"] if x["id"] == C[2])
    ok(row["documentTypeName"] == f"{PREFIX} A" and row["stateName"] and row["validity"] == V["Soon"] and row["daysLeft"] == 5 and row["createdByName"], "register row carries names, validity and days left")
    ok(ids(call(entry, f"reports/register?typeId={ta}&versions=all").json()) == {C[n] for n in (1, 2, 3, 4, 5, 6, 7, 8, 11, 12)}, "versions=all adds the replaced version, still no draft")
    ok(ids(call(admin, f"reports/register?typeId={tb}").json()) == {C[10], C[13]}, "register type B")
    ok(ids(call(admin, f"reports/register?typeId={ta}&validity={V['Expired']}").json()) == {C[1]}, "validity filter: expired")
    ok(ids(call(admin, f"reports/register?typeId={ta}&status={ST['Rejected']}").json()) == {C[8], C[12]}, "status filter: rejected")
    ok(ids(call(admin, f"reports/register?typeId={ta}&stateId=999999").json()) == set(), "state filter with no match")
    ok(ids(call(admin, f"reports/register?typeId={ta}&dateBasis=expiry&dateFrom={TODAY + dt.timedelta(days=1)}&dateTo={TODAY + dt.timedelta(days=10)}").json()) == {C[2]}, "date range on expiry")
    ok(ids(call(admin, f"reports/register?typeId={ta}&dateBasis=issue&dateTo={TODAY - dt.timedelta(days=300)}").json()) == {C[3]}, "date range on issue")
    ok(ids(call(admin, f"reports/register?typeId={tb}&createdBy={U['qa.admin']}").json()) == {C[10]}, "created-by filter")
    ok(ids(call(appr, "reports/register").json()) & set(C.values()) == {C[2], C[6], C[7], C[12], C[13]}, "State approver sees only certificates at / through the State stage")
    ok(ids(call(gov, "reports/register").json()) & set(C.values()) == {C[2], C[7], C[8]}, "Government approver sees only certificates at / through the Government stage")
    ok(ids(call(watch, f"reports/register?typeId={tb}").json()) == {C[10], C[13]}, "watcher sees everything")

    print("reports: expiry")
    ok(ids(call(admin, f"reports/expiry?typeId={ta}").json()) == {C[2]}, "expiry default window 30: certificate 2")
    r = call(admin, f"reports/expiry?window=60&typeId={ta}").json()
    ok([x["id"] for x in r["rows"]] == [C[2], C[4]], "window 60: soonest expiry first")
    ok(r["totals"]["expiringSoon"] == 1 and r["totals"]["valid"] == 1 and r["total"] == 2, f"window 60 totals {r['totals']}")
    ok(ids(call(admin, f"reports/expiry?window=90&typeId={ta}").json()) == {C[2], C[4]}, "window 90 (certificate 3 expires in 100 days)")
    ok(ids(call(admin, f"reports/expiry?window=expired&typeId={ta}").json()) == {C[1]}, "window expired: certificate 1 only (superseded 5 is not current)")
    ok(ids(call(admin, f"reports/expiry?window=90&typeId={tb}").json()) == set(), "type B has nothing expiring in 90 days")
    ok(ids(call(appr, "reports/expiry?window=expired").json()) & set(C.values()) == set(), "State approver sees no expired certificate (1 was never at their stage)")

    print("reports: turnaround")
    r = call(admin, f"reports/turnaround?typeId={ta}").json()
    ok([x["id"] for x in r["rows"]] == [C[2]], "turnaround type A: the one completed certificate with a submission date")
    x = r["rows"][0]
    ok((x["stateDays"], x["centralDays"], x["governmentDays"], x["totalDays"]) == (2.0, None, 3.0, 5.0), f"days spent at State 2, at Government 3 (from the State approval), total 5 ({x['stateDays']}, {x['centralDays']}, {x['governmentDays']}, {x['totalDays']})")
    ok(r["totals"]["avgTotalDays"] == 5.0 and r["totals"]["avgStateDays"] == 2.0 and r["totals"]["avgGovernmentDays"] == 3.0, f"turnaround averages {r['totals']}")
    r = call(admin, f"reports/turnaround?typeId={tb}").json()
    ok([x["id"] for x in r["rows"]] == [C[10]] and r["rows"][0]["totalDays"] == 0 and r["rows"][0]["stateDays"] is None, "approved with no approval stage: total 0 days")

    print("reports: renewals")
    r = call(admin, f"reports/renewals?typeId={ta}").json()
    ok(ids(r) == {C[3], C[6]}, "renewals: the two renewal versions")
    x = next(y for y in r["rows"] if y["id"] == C[3])
    ok(x["previousExpiry"] is not None and x["previousExpiry"].startswith(str(TODAY - dt.timedelta(days=50))) and x["status"] == ST["Approved"] and x["versionNo"] == 2,
       "renewal row shows the expiry it replaces")
    ok(r["totals"]["approved"] == 1 and r["totals"]["pending"] == 1, f"renewal totals {r['totals']}")
    ok(ids(call(appr, "reports/renewals").json()) & set(C.values()) == {C[6]}, "State approver sees only the renewal pending at their stage")

    print("a caller cannot widen what they see")
    ok(ids(call(appr, f"reports/register?typeId={ta}&createdBy={U['qa.admin']}").json()) == set(), "filters narrow the visible set, never widen it")
    ok(cards(dash(appr, "approver", "&stateId=999999").json())["pendingState"] == 0, "approver dashboard honours the state filter")

finally:
    try:
        con.close()
    except Exception:
        pass
    cleanup()

print(f"\n{len(PASSED)} checks passed, {len(FAILED)} failed")
if FAILED:
    for f in FAILED:
        print("  FAILED: " + f)
    sys.exit(1)
