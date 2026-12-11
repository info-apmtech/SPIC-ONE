"""
Seeds a varied set of Compliance certificates into the LOCAL database through the local API (never the live
API), for the dashboard / reports pages and manual testing. It is NOT a check and does not clean up.

    python tools/compliance-api-check/compliance_seed_demo.py --base http://localhost:5131

Needs the Task 6 setup (the five document types, specialties, approval settings State/Central = designation 11
"QA Compliance Approver", Government = 12, watcher = 13) and the local QA users:
  qa.cmpentry  creates, uploads, submits, renews, resubmits
  qa.cmpappr   State and Central approver
  qa.cmpgov    Government approver
Each certificate gets a small PDF and is walked to its target: draft, pending at State / Central / Government,
rejected (with a reason), or approved (with dates making it valid, expiring within its reminder window, or
expired). Two get approved renewals (v2 current, v1 history) and one an open renewal.
Refuses to run twice (it looks for its own remarks marker) unless --force.
"""
import argparse
import datetime as dt
import sys
import urllib.parse

import requests

P = argparse.ArgumentParser()
P.add_argument("--base", default="http://localhost:5131/")
P.add_argument("--password", default="QaPass@2026#")
P.add_argument("--force", action="store_true")
A = P.parse_args()
if urllib.parse.urlparse(A.base).hostname not in ("localhost", "127.0.0.1", "::1"):
    sys.exit("Refusing to run against a non-local API (host must be localhost, 127.0.0.1 or ::1).")
BASE = A.base.rstrip("/") + "/api/Compliance/"
MARK = "(demo)"
STATE, CENTRAL, GOV = 1, 2, 3
APPROVED = 4
TODAY = (dt.datetime.now(dt.timezone.utc) + dt.timedelta(hours=5, minutes=30)).date()


def login(user):
    r = requests.post(A.base.rstrip("/") + "/api/Authentication/login", json={"userName": user, "password": A.password}, timeout=30)
    if r.status_code != 200:
        sys.exit(f"login {user} failed: {r.status_code} {r.text[:150]}")
    t = r.json().get("token") or r.json().get("Token")
    s = requests.Session()
    s.headers["Authorization"] = "Bearer " + (t[7:] if t.lower().startswith("bearer ") else t)
    return s


def call(s, method, path, ok=(200,), **kw):
    r = s.request(method, BASE + path, timeout=120, **kw)
    if r.status_code not in ok:
        sys.exit(f"{method} {path} -> {r.status_code} {r.text[:300]}")
    return r.json() if r.content else None


entry, appr, gov = login("qa.cmpentry"), login("qa.cmpappr"), login("qa.cmpgov")

existing = call(entry, "GET", "certificates?pageSize=100")["items"]
if any(MARK in (c.get("remarks") or "") for c in existing) and not A.force:
    sys.exit("Demo certificates already exist (remarks contain '(demo)'); use --force to add another set.")

types = {t["name"]: t for t in call(entry, "GET", "document-types/active")}
specs = {s["name"]: s["id"] for s in call(entry, "GET", "specialties/active")}
for need in ("AV Van License", "State License", "Retailer License", "Wholesaler License", "Insurance Certificate"):
    if need not in types:
        sys.exit(f"Document type '{need}' is missing - run the Task 6 setup first.")
dealers = call(entry, "GET", "lookups/dealers?stateId=1")
if not dealers:
    sys.exit("No active dealers with a code in state 1.")


def d(days):
    return (TODAY + dt.timedelta(days=days)).isoformat()


def pdf(name):
    return [("files", (name, b"%PDF-1.4\n% compliance demo certificate\n%%EOF\n", "application/pdf"))]


def body(type_name, issue, expiry, remarks, dealer=0, hq=1, spec=None, reminder=None):
    t = types[type_name]
    vis = {f["fieldKey"] for f in t["fields"] if f["isVisible"]}
    b = {"documentTypeId": t["id"], "dateOfIssue": issue, "dateOfExpiry": expiry,
         "reminderDays": reminder if reminder is not None else t["defaultReminderDays"], "remarks": f"{remarks} {MARK}", "submit": False}
    if 0 in vis: b["stateId"] = 1
    if 1 in vis: b["regionId"] = 1
    if 2 in vis: b["headquarterId"] = hq
    if 3 in vis: b["entityDealerId"] = dealers[dealer % len(dealers)]["id"]
    if 4 in vis: b["specialtyId"] = specs.get(spec or "Fire") or list(specs.values())[0]
    return b


def approve(cid, upto, last_gov=True):
    """Approve the required stages in order until the certificate reaches `upto` (a stage number) or is done."""
    for _ in range(3):
        c = call(entry, "GET", f"certificates/{cid}")
        stage = c.get("pendingStage")
        if stage is None or stage == upto:
            return c
        who = gov if stage == GOV else appr
        dto = {"stage": stage, "comments": {STATE: "Checked at state level; documents in order.",
                                             CENTRAL: "Reviewed at head office; recommended.",
                                             GOV: "Verified with the department."}[stage]}
        if stage == GOV:
            dto.update(checkList="Original licence, fee challan, vehicle RC", feeReceiptNo=f"FR-{cid:05d}")
        call(who, "POST", f"approvals/{cid}/approve", json=dto)
    return call(entry, "GET", f"certificates/{cid}")


def make(type_name, issue, expiry, remarks, target, **kw):
    """target: draft | state | central | gov | approved | reject-state | reject-central | reject-gov"""
    c = call(entry, "POST", "certificates", json=body(type_name, issue, expiry, remarks, **kw))
    cid = c["id"]
    call(entry, "POST", f"certificates/{cid}/files", files=pdf(f"{type_name.lower().replace(' ', '-')}-{cid}.pdf"))
    if target == "draft":
        return cid
    call(entry, "POST", f"certificates/{cid}/submit")
    stop = {"state": STATE, "central": CENTRAL, "gov": GOV, "approved": None,
            "reject-state": STATE, "reject-central": CENTRAL, "reject-gov": GOV}[target]
    approve(cid, stop)
    if target.startswith("reject-"):
        who = gov if stop == GOV else appr
        call(who, "POST", f"approvals/{cid}/reject", json={"stage": stop, "comments": "Licence copy is not legible; please upload a clear scan."})
    return cid


def renew(cid, issue, expiry, target):
    new_id = call(entry, "POST", f"certificates/{cid}/renew")["id"]
    old = call(entry, "GET", f"certificates/{new_id}")
    b = {"documentTypeId": old["documentTypeId"], "stateId": old["stateId"], "regionId": old["regionId"], "headquarterId": old["headquarterId"],
         "entityDealerId": old["entityDealerId"], "specialtyId": old["specialtyId"], "dateOfIssue": issue, "dateOfExpiry": expiry,
         "reminderDays": old["reminderDays"], "remarks": f"Annual renewal {MARK}", "submit": False}
    call(entry, "PUT", f"certificates/{new_id}", json=b)
    call(entry, "POST", f"certificates/{new_id}/files", files=pdf(f"renewal-{new_id}.pdf"))
    if target == "draft":
        return new_id
    call(entry, "POST", f"certificates/{new_id}/submit")
    approve(new_id, {"state": STATE, "central": CENTRAL, "gov": GOV, "approved": None}[target])
    return new_id


made = []
# AV Van License (reminder 30)
made.append(make("AV Van License", d(-300), d(400), "Annual licence - Madurai van", "approved"))
made.append(make("AV Van License", d(-340), d(20), "Van licence nearing expiry", "approved"))          # expiring soon
made.append(make("AV Van License", d(-400), d(-35), "Old van licence", "approved"))                    # expired
made.append(make("AV Van License", d(-5), d(360), "New van for Chennai HQ", "state"))
made.append(make("AV Van License", d(-2), d(363), "Second van", "draft"))
# State License (reminder 45)
made.append(make("State License", d(-200), d(530), "State trade licence", "approved"))
made.append(make("State License", d(-330), d(40), "State licence - renewal due", "approved"))         # expiring soon
made.append(make("State License", d(-10), d(720), "State licence - new outlet", "central"))
made.append(make("State License", d(-20), d(345), "State licence - warehouse", "reject-central"))     # rejected
# Retailer License (reminder 22)
made.append(make("Retailer License", d(-100), d(265), "Retailer licence", "approved", dealer=0))
made.append(make("Retailer License", d(-350), d(10), "Retailer licence - expiring", "approved", dealer=1))  # expiring soon
made.append(make("Retailer License", d(-500), d(-120), "Retailer licence - lapsed", "approved", dealer=2))   # expired
made.append(make("Retailer License", d(-3), d(362), "Retailer licence - new dealer", "gov", dealer=3, hq=6))
# Wholesaler License (reminder 31)
made.append(make("Wholesaler License", d(-60), d(305), "Wholesale licence", "approved", dealer=4))
made.append(make("Wholesaler License", d(-7), d(358), "Wholesale licence - new godown", "state", dealer=5))
made.append(make("Wholesaler License", d(-380), d(-15), "Wholesale licence - expired", "approved", dealer=1))  # expired
# Insurance Certificate (reminder 12)
made.append(make("Insurance Certificate", d(-180), d(185), "Stock insurance", "approved", dealer=0, spec="Stock"))
made.append(make("Insurance Certificate", d(-357), d(8), "Fire insurance - renew soon", "approved", dealer=2, spec="Fire"))  # expiring soon
made.append(make("Insurance Certificate", d(-1), d(364), "Transit insurance", "gov", dealer=3, spec="Transit"))
made.append(make("Insurance Certificate", d(-4), d(361), "Vehicle insurance", "central", dealer=4, spec="Vehicle"))

# Renewals: two completed (v2 current), one in progress (pending at State).
r1 = made[2]   # expired AV Van -> renewed and approved
made.append(renew(r1, d(-30), d(335), "approved"))
r2 = made[11]  # lapsed retailer -> renewed and approved
made.append(renew(r2, d(-15), d(350), "approved"))
r3 = made[1]   # expiring AV Van -> renewal pending at State
made.append(renew(r3, d(0), d(365), "state"))

by = {}
for cid in made:   # by id: State License hides Remarks, so the marker is not on every row
    c = call(entry, "GET", f"certificates/{cid}")
    key = ("current " if c["isCurrent"] else "history ") + str(c["status"])
    by[key] = by.get(key, 0) + 1
print(f"seeded {len(made)} certificates (ids {min(made)}-{max(made)}); status counts by currency: {dict(sorted(by.items()))}")
