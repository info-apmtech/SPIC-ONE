"""
Compliance expiry job check (LOCAL database only). The job is not reachable over HTTP, so this is a three-step
procedure around an API start (the hosted service runs 60 seconds after start-up):

    python tools/compliance-api-check/compliance_expiry_check.py seed
    (start the API locally with Compliance__ExpiryJobEnabled=true - the job is OFF by default - and leave
     Compliance__EmailEnabled unset so email stays off; wait ~90 s (60 s start-up delay); stop it)
    python tools/compliance-api-check/compliance_expiry_check.py verify
    (start the API again the same way, wait ~90 s, stop it)
    python tools/compliance-api-check/compliance_expiry_check.py verify --again   # nothing new may appear
    python tools/compliance-api-check/compliance_expiry_check.py cleanup

seed    inserts current Approved certificates (type "CHK Exp", created by qa.cmpentry): expired (expiry today-3),
        expiring soon (today+4, reminder 30), valid (today+90) and an expired NON-current one. It also sets the
        State approver / watcher designations and remembers nothing else, so run cleanup afterwards.
    python tools/compliance-api-check/compliance_expiry_check.py verify --off   # API started WITHOUT the switch: nothing stamped, no rows
verify  asserts: the expired and expiring certificates are stamped once, the valid and non-current ones are not,
        creator (qa.cmpentry) and watcher (qa.cmpwatch) have exactly one notification each per notice, nobody else has.
"""
import argparse
import datetime as dt
import sys

import psycopg2

P = argparse.ArgumentParser()
P.add_argument("step", choices=["seed", "verify", "cleanup"])
P.add_argument("--off", action="store_true", help="verify nothing was stamped or notified (job switch absent)")
P.add_argument("--again", action="store_true", help="verify a second start-up changed nothing")
P.add_argument("--db", default="host=localhost port=5432 dbname=spicone_dev user=postgres password=1234")
A = P.parse_args()
if "host=localhost" not in A.db:
    sys.exit("Refusing to touch a non-local database.")
TODAY = (dt.datetime.now(dt.timezone.utc) + dt.timedelta(hours=5, minutes=30)).date()
NAME = "CHK Exp"
con = psycopg2.connect(A.db)
cur = con.cursor()
FAILED = []


def ok(cond, msg):
    if not cond:
        FAILED.append(msg)
    print(("  ok    " if cond else "  FAIL  ") + msg)


def uid(name):
    cur.execute('SELECT "Id" FROM "AppUsers" WHERE "UserName" = %s', (name,))
    return cur.fetchone()[0]


def type_id():
    cur.execute('SELECT "Id" FROM "ComplianceDocumentTypes" WHERE "Name" = %s', (NAME,))
    r = cur.fetchone()
    return r[0] if r else None


def certs():
    cur.execute('SELECT "Id","Remarks","ExpiringNotifiedAt","ExpiredNotifiedAt" FROM "ComplianceCertificates" WHERE "DocumentTypeId" = %s ORDER BY "Id"', (type_id(),))
    return {r[1]: r for r in cur.fetchall()}


if A.step == "seed":
    cur.execute('INSERT INTO "ComplianceDocumentTypes"("Name","DefaultReminderDays","RequiresStateApproval","RequiresCentralApproval","RequiresGovernmentApproval","IsActive","CreatedAt") VALUES (%s,30,false,false,false,true,now()) RETURNING "Id"', (NAME,))
    tid = cur.fetchone()[0]
    cur.execute('SELECT "Id","DesignationId" FROM "AppUsers" WHERE "UserName" = %s', ("qa.cmpwatch",))
    cur.execute('SELECT "Id" FROM "ComplianceSettings" WHERE "Id" = 1')
    if not cur.fetchone():
        cur.execute('INSERT INTO "ComplianceSettings"("Id") VALUES (1)')
    cur.execute('UPDATE "ComplianceSettings" SET "WatcherDesignationId" = 13 WHERE "Id" = 1')
    creator = uid("qa.cmpentry")
    for remark, expiry, current in (("expired", -3, True), ("soon", 4, True), ("valid", 90, True), ("old", -3, False)):
        d = dt.datetime.combine(TODAY + dt.timedelta(days=expiry), dt.time())
        cur.execute('''INSERT INTO "ComplianceCertificates"("CertificateGroupId","VersionNo","IsRenewal","IsCurrent","DocumentTypeId","StateId","DateOfIssue","DateOfExpiry",
            "ReminderDays","Status","ReqState","ReqCentral","ReqGovernment","Remarks","CreatedByUserId","CreatedByName","CreatedAt")
            VALUES (gen_random_uuid(),1,false,%s,%s,1,%s,%s,30,4,false,false,false,%s,%s,'qa.cmpentry',now())''',
                    (current, tid, d - dt.timedelta(days=365), d, remark, creator))
    con.commit()
    print("seeded 4 certificates (expired, soon, valid, old non-current) and the watcher designation")
elif A.step == "verify":
    c = certs()
    if A.off:
        ok(all(v[2] is None and v[3] is None for v in c.values()), "switch absent: no certificate was stamped")
        cur.execute('SELECT count(*) FROM "ComplianceNotifications" WHERE "CertificateId" = ANY(%s)', ([v[0] for v in c.values()],))
        ok(cur.fetchone()[0] == 0, "switch absent: no notification rows")
        con.close()
        sys.exit(1 if FAILED else 0)
    entry, watch, appr = uid("qa.cmpentry"), uid("qa.cmpwatch"), uid("qa.cmpappr")
    ids = {k: v[0] for k, v in c.items()}
    ok(c["expired"][3] is not None and c["expired"][2] is not None, "expired: ExpiredNotifiedAt stamped (and no late 'expiring soon' notice owed)")
    ok(c["soon"][2] is not None and c["soon"][3] is None, "soon: ExpiringNotifiedAt stamped, ExpiredNotifiedAt not")
    ok(c["valid"][2] is None and c["valid"][3] is None, "valid: untouched")
    ok(c["old"][2] is None and c["old"][3] is None, "non-current: untouched")

    def count(user, cert, typ):
        cur.execute('SELECT count(*) FROM "ComplianceNotifications" WHERE "TargetUserId"=%s AND "CertificateId"=%s AND "Type"=%s', (user, ids[cert], typ))
        return cur.fetchone()[0]

    for who, user in (("creator", entry), ("watcher", watch)):
        ok(count(user, "expired", 5) == 1, f"{who}: exactly one 'Certificate expired' notification")
        ok(count(user, "soon", 4) == 1, f"{who}: exactly one 'Certificate expiring soon' notification")
        ok(count(user, "valid", 4) + count(user, "valid", 5) + count(user, "old", 5) + count(user, "old", 4) == 0, f"{who}: nothing for the valid or non-current certificates")
    ok(count(appr, "expired", 5) + count(appr, "soon", 4) == 0, "an unrelated approver gets nothing")
    cur.execute('SELECT count(*) FROM "ComplianceNotifications" WHERE "CertificateId" = ANY(%s)', (list(ids.values()),))
    ok(cur.fetchone()[0] == 4, "four notification rows in total (2 notices x creator + watcher)")
    cur.execute('SELECT "Title","Message" FROM "ComplianceNotifications" WHERE "CertificateId"=%s AND "TargetUserId"=%s', (ids["expired"], entry))
    print("  sample:", cur.fetchone())
    cur.execute('SELECT "Title","Message" FROM "ComplianceNotifications" WHERE "CertificateId"=%s AND "TargetUserId"=%s', (ids["soon"], watch))
    print("  sample:", cur.fetchone())
else:
    tid = type_id()
    cur.execute('SELECT "Id" FROM "ComplianceCertificates" WHERE "DocumentTypeId" = %s', (tid,))
    cids = [r[0] for r in cur.fetchall()]
    cur.execute('DELETE FROM "ComplianceNotifications" WHERE "CertificateId" = ANY(%s)', (cids,))
    cur.execute('DELETE FROM "ComplianceCertificates" WHERE "Id" = ANY(%s)', (cids,))
    cur.execute('DELETE FROM "ComplianceDocumentTypes" WHERE "Id" = %s', (tid,))
    cur.execute('SELECT count(*) FROM "ComplianceCertificates"')
    if cur.fetchone()[0] == 0:
        cur.execute('DELETE FROM "ComplianceSettingStates" WHERE "SettingId" = 1')
        cur.execute('DELETE FROM "ComplianceSettings" WHERE "Id" = 1')
    print(f"cleaned up {len(cids)} certificates")
con.commit()
con.close()
if FAILED:
    sys.exit(1)
