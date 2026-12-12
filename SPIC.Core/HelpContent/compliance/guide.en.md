---
module: compliance
title: Compliance (licences and certificates)
icon: bi-shield-check
order: 70
category: Administration
color: #0b6b3a
example: AV Van License · v2 · Tamil Nadu
updated: 2026-12-11
note: New module: track licences and certificates, approvals, renewals and expiry reminders
---

::: section overview
title: What this module does for you
kind: overview

Keep every licence and certificate (for example an AV Van License or an insurance certificate) in one place. Add it with its dates and file, get it approved, and renew it before it expires. The app reminds you when the expiry date comes near.

- record | icon: bi-file-earmark-plus | color: #0b6b3a
  title: Add the certificate
  text: Choose the document type, fill the dates and upload the file.
- approve | icon: bi-shield-check | color: #d97706
  title: Up to three approvals
  text: State, Central and Government approvers check it, only the stages that type needs.
- renew | icon: bi-arrow-repeat | color: #2563eb
  title: Reminders and renewal
  text: Before expiry you get a reminder. Renew it and the new version goes through the same approvals.
:::

::: section flow
title: How a certificate moves, and who acts
kind: flow

Each row is a person and each box is a step. A document type may skip a stage: then the certificate goes straight to the next one. Tap a step to see what happens there.

- creator | type: lane | color: #0b6b3a
  title: Creator
  sub: Adds and renews certificates
- state | type: lane | color: #0d9488
  title: State approver
  sub: First check
- central | type: lane | color: #2563eb
  title: Central approver
  sub: Head office
- government | type: lane | color: #7c3aed
  title: Government approver
  sub: Final stage
- create | lane: creator | col: 1 | icon: bi-pencil-square | color: #64748b | next: state-check | screen: add-certificate
  title: Add and submit
  status: Draft
  text: Fill the form and press **Submit Document**. **Save as draft** keeps it only for you.
- state-check | lane: state | col: 2 | icon: bi-geo-alt | color: #d97706 | next: central-check | return: create | screen: review-approve
  title: State approval
  status: Pending State
  text: The State approver checks the details and the file, writes a comment and approves or rejects.
- central-check | lane: central | col: 3 | icon: bi-building | color: #d97706 | next: government-check | return: create | screen: review-approve
  title: Central approval
  status: Pending Central
  text: The Central approver at head office checks it next.
- government-check | lane: government | col: 4 | icon: bi-bank | color: #d97706 | next: approved | return: create | screen: review-approve
  title: Government approval
  status: Pending Government
  text: The Government approver also fills the **CHECK LIST** and the **FEE RECEIPT** number.
- approved | lane: creator | col: 5 | icon: bi-patch-check | color: #16a34a | next: renew | screen: certificate-details
  title: Approved
  status: Approved
  text: The last needed approver presses **Approve & Complete**. The certificate is now valid until its expiry date.
- renew | lane: creator | col: 6 | icon: bi-arrow-repeat | color: #2563eb | screen: renew-certificate
  title: Remind and renew
  status: Expiring soon
  text: Near the expiry date you get a reminder. Press **Renew**, add the new dates and file, and submit. The new version runs the same approvals.
- rejected | lane: creator | col: 3 | icon: bi-x-octagon | color: #dc2626 | kind: exception | from: state-check | to: create | screen: resubmit-rejected
  title: Rejected and sent back
  status: Rejected
  text: Any approver can reject with a reason. It comes back to the creator, who fixes it and presses **Resubmit Document**. Approval starts again from the first stage.
:::

::: section statuses
title: Every status you can see
kind: statuses

- draft | color: #64748b
  label: Draft
  text: Saved but not sent. Only the creator sees it and can change it.
- pending-state | color: #d97706
  label: Pending State
  text: Waiting for the State approver.
- pending-central | color: #d97706
  label: Pending Central
  text: Waiting for the Central approver.
- pending-government | color: #d97706
  label: Pending Government
  text: Waiting for the Government approver.
- approved | color: #16a34a
  label: Approved
  text: All needed approvals are done.
- rejected | color: #dc2626
  label: Rejected
  text: Sent back to the creator with a reason. Fix it and resubmit.
- valid | color: #16a34a
  label: Valid
  text: Approved and the expiry date is still far away.
- expiring | color: #f59e0b
  label: Expiring soon
  text: The expiry date is within the reminder days. Start the renewal now.
- expired | color: #b91c1c
  label: Expired
  text: The expiry date has passed. Renew it as soon as possible.
- superseded | color: #475569
  label: Superseded
  text: An older version. A newer, approved version has replaced it.
:::

::: section roles
title: Who does what
kind: roles

Your card is highlighted. You only see the screens your designation can use.

- creator | color: #0b6b3a
  title: Certificate creator
  - Add certificates and upload the files
  - Fix and resubmit rejected certificates
  - Renew certificates before they expire
- approvers | color: #d97706
  title: State, Central and Government approvers
  - Check certificates waiting at your stage
  - Approve, or reject with a reason
  - Add or remove files while it is at your stage
- watcher | color: #2563eb
  title: Compliance watcher (management)
  - See every certificate in every state
  - Read the dashboard and reports
  - Receive every notification
- admin | color: #374151 | roles: Admin, SuperAdmin
  title: Compliance administrator
  - Create document types and choose their fields
  - Choose the approver designations and stages
  - Set the reminder days
:::

::: section faq
title: Problems and answers
kind: faq

- rejected-what-now | popular: true
  q: My certificate was rejected. What do I do?
  a: Open it and read the reason in the red box. Press **Edit & Resubmit**, correct it, and press **Resubmit Document**. Approval starts again from the first stage.
- renew-missing | popular: true
  q: I do not see Renew on my certificate
  a: **Renew** shows only on the current, **Approved** version, and only when no renewal is already open. You also need the Entry right on certificates.
- not-approver
  q: The Approvals page says "You are not an approver"
  a: Your designation is not chosen as an approver on the **Certificate Configuration** page. Ask your administrator.
- submit-refused
  q: Submit Document shows a message and does not send
  a: A required field is empty, the file is too big, or a needed approval stage has no approver yet. Read the message, fix it and press **Submit Document** again.
- old-version
  q: Why does the list show an older version?
  a: The list shows current versions only while **Current only** is ticked. Untick it to see older versions too.
:::

::: section dashboard
title: Read the Compliance Dashboard
routes: /Compliance/Dashboard, /Compliance
minutes: 2
tour: 1 > [data-help=cmp-dash-views] | 2 > [data-help=cmp-dash-filters] | 3 > [data-help=cmp-dash-kpis] | 4 > [data-help=cmp-dash-charts] | 5 > [data-help=cmp-dash-list]
screenshot: dashboard.png
hotspots: 1 @ 2.6,12.7,94.8,5 | 2 @ 2.6,20.1,94.8,11.2 | 3 @ 2.6,33.7,94.8,16 | 4 @ 2.6,77.2,94.8,22.8 | 5 @ -
screenshot-phone: dashboard.phone.jpg
hotspots-phone: 1 @ 3.1,10.2,93.8,4.2 | 2 @ 3.1,15.4,93.8,15.4 | 3 @ 3.1,31.7,93.8,22.7 | 4 @ 3.1,80.2,93.8,19.8 | 5 @ -

**What this screen is for**
The **Compliance Dashboard** shows how many certificates are valid, expiring or waiting, and what needs your action. It has three views: **My documents** for creators, **Approvals** for approvers and **Management** for the watcher and administrators.

1. If you see more than one view, choose **My documents**, **Approvals** or **Management** at the top.
2. Choose a **State** or **Document type** to narrow the numbers. **Validity** is not shown in the **Approvals** view. Press **Clear filters** to see everything again.
3. Read the cards, such as **Valid**, **Expiring soon**, **Expired** and **Pending approval**. Tap a card to open the matching list.
4. **Certificate Health** shows the share of valid certificates. **Validity Trend** shows how many expire in each of the next 6 months.
5. Below, **Needs my attention** (or **Certificates requiring attention**) lists expired, expiring and returned certificates. In the **Approvals** view, **Waiting for my approval** lists your queue with a **Review** button.

> Tip: The **Management** view also shows the **Approval pipeline** and the **State-wise status** table.

## Common problems

- **The dashboard shows only one view.** You see only the views your designation allows.
- **All numbers are zero.** Your filters may be too narrow. Press **Clear filters**.
:::

::: section add-certificate
title: Add a new certificate
routes: /Compliance/Certificates
for: ComplianceCertificates.Entry
minutes: 3
tour: 1 > [data-help=cmp-cert-type] | 2 > [data-help=cmp-cert-form] | 3 > [data-help=cmp-cert-form] | 4 > [data-help=cmp-cert-actions] | 5 > [data-help=cmp-cert-recent]
screenshot: add-certificate.png
hotspots: 1 @ 4.6,14.9,44.7,9.9 | 2 @ 2.6,12.7,48.7,21.2 | 3 @ 2.6,12.7,48.7,21.2 | 4 @ 4.6,26.8,44.7,4.8 | 5 @ 53.1,12.7,44.2,87.3
screenshot-phone: add-certificate.phone.jpg
hotspots-phone: 1 @ 6.9,8.2,86.2,5.7 | 2 @ 3.1,7.2,93.8,12 | 3 @ 3.1,7.2,93.8,12 | 4 @ 6.9,15.1,86.2,3 | 5 @ 3.1,20.5,93.8,52.6

**What this screen is for**
Use the **Add New Document / Request** form on the **Certificates** page to record a licence or certificate and send it for approval.

1. In **Document / Application Type**, choose the type. The form changes and shows only the fields this type needs. A red star marks a required field.
2. Fill the fields, for example **State**, **Region**, **HQ**, **Entity (dealer)**, **Specialty**, **Date of Issue**, **Date of Expiry** and **Reminder Days**. Choose the State first, then the Region, then the HQ.
3. Under **Upload Doc**, tap **Upload A File** or drag the file into the box. Add **Remarks / Notes** if needed.
4. Press **Submit Document** to send it for approval, or **Save as draft** to finish later. **Clear Form** empties the form.
5. Your new record appears on the right under **Submitted Records & Status**. Tap **Details** to follow it.

> Tip: If the type needs no approval, the certificate is approved as soon as you submit it.

## Fields explained

| Field | What to enter |
|---|---|
| **Document / Application Type** | The kind of certificate. Required. |
| **Entity (dealer)** | Type the dealer's name or code and pick it from the list. |
| **Date of Expiry** | The last valid day. Reminders count back from this date. |
| **Reminder Days** | How many days before expiry the reminder starts. |
| **Upload Doc** | PDF, JPG, PNG, WEBP, DOC or DOCX, up to 10 MB each. |

## Common problems

- **I do not see the form.** Adding needs the Entry right on certificates. Ask your administrator.
- **The file was refused.** Use one of the listed file types, up to 10 MB.
- **The upload or submit failed.** Your work is kept as a draft. Press **Submit Document** again.
:::

::: section certificate-list
title: Find and manage certificates
routes: /Compliance/Certificates
minutes: 2
screenshot: certificate-list.png
screenshot-phone: certificate-list.phone.jpg

**What this screen is for**
Below the form, the **Certificates** page lists every certificate you can see, with its dates, file and status.

1. Use the filters: **Document type**, **State**, **Status** and **Validity**.
2. **Current only** hides older versions. **Mine** shows only certificates you added.
3. In the **Status** column, see the approval status and, for approved ones, **Valid**, **Expiring soon** or **Expired**.
4. Tap the file name in **Uploaded Doc** to open the file.
5. Press **View** to open the details. Press **Edit** to change a **Draft** or **Rejected** certificate.
6. Tap the three dots for more: **Renew**, **History** and **Delete draft**.

> Careful: **Delete draft** removes the draft and its files. It cannot be undone.

## Common problems

- **No certificates match these filters.** Press **Clear filters**.
- **There is no Edit button.** Only the creator can change a **Draft** or **Rejected** certificate. Others can only view.
:::

::: section certificate-details
title: See a certificate's details
routes: /Compliance/Certificates/{id}
minutes: 2
screenshot: certificate-details.png
screenshot-phone: certificate-details.phone.jpg

**What this screen is for**
The **Certificate Details** screen shows everything about one certificate: its status, where it is in the approvals, its files and every earlier version.

1. Open a certificate with **View** in the list, or **Details** on a record card.
2. At the top, see the status, the validity and how many days are left (or overdue).
3. **Approval progress** shows each stage the type needs and which ones are done.
4. **Details** shows the dates and location. **Files** lists the uploaded files: tap one to open it.
5. **Approver comments** shows what each approver wrote. At the Government stage you also see the **Check list** and **Fee receipt no**.
6. **Version history** lists every version (first issue and renewals). **Activity** lists every step with the time and the person.
7. Use the buttons at the bottom when they appear: **Edit draft**, **Edit & Resubmit**, **Renew**, **Delete draft**, or **Review** for an approver.

## Common problems

- **I see "Earlier version".** This version was replaced. Tap **Go to the current version**.
- **"Could not load this certificate".** It may not be visible for your state or designation.
:::

::: section resubmit-rejected
title: Fix and resubmit a rejected certificate
routes: /Compliance/Certificates, /Compliance/Certificates/{id}
minutes: 2

**What this screen is for**
When an approver rejects your certificate, it comes back to you with a reason and a notification. You correct it and send it again.

1. Open the notification, or find the certificate with the **Rejected** status.
2. Read the red **Rejected at** box. It shows the stage and the reason.
3. Press **Edit & Resubmit** (on the details page) or **Edit** (in the list). The form opens with your data.
4. Correct the fields. Remove a wrong file with the bin icon and upload the right one.
5. Press **Resubmit Document**. Approval starts again from the first stage.

## Common problems

- **I cannot edit the certificate.** Only its creator can edit a rejected certificate.
:::

::: section renew-certificate
title: Renew a certificate before it expires
routes: /Compliance/Certificates, /Compliance/Certificates/{id}
for: ComplianceCertificates.Entry
minutes: 2

**What this screen is for**
Renewing makes a new version of an approved certificate. The old version stays valid until the renewal is fully approved.

1. Find the certificate. **Expiring soon** and **Expired** ones also show on the dashboard.
2. Press **Renew** on the details page, or tap the three dots in the list and choose **Renew**.
3. The form opens with the type, location, entity and specialty already filled. A yellow box shows **Renewal of** and the previous expiry date.
4. Enter the new **Date of Issue** and **Date of Expiry**, and upload the new certificate file.
5. Press **Submit Document**. The renewal runs the same approvals as before.

> Tip: When the renewal is approved, it becomes the current version and the old one shows as **Superseded**.

## Common problems

- **Renew is missing.** A renewal may already be open, or this is not the current approved version.
- **I started a renewal by mistake.** Open it and use **Delete draft**.
:::

::: section approvals-list
title: See certificates waiting for my approval
routes: /Compliance/Approvals
minutes: 2
tour: 1 > [data-help=cmp-appr-tabs] | 2 > [data-help=cmp-appr-buckets] | 3 > [data-help=cmp-appr-list] | 4 > [data-help=cmp-appr-list]
screenshot: approvals-list.png
hotspots: 1 @ 2.7,12.8,94.6,5.4 | 2 @ 4.2,19.8,32,5 | 3 @ 2.6,12.7,94.8,49.7 | 4 @ 2.6,12.7,94.8,49.7
screenshot-phone: approvals-list.phone.jpg
hotspots-phone: 1 @ 3.3,8,93.3,3.7 | 2 @ 7.4,12.9,85.1,6.6 | 3 @ 3.1,8,93.8,84.2 | 4 @ 3.1,8,93.8,84.2

**What this screen is for**
The **Approvals** page lists certificates waiting at your stage, and the ones you approved or rejected.

1. Choose your stage tab: **State**, **Central** or **Government**. You see only the stages your designation approves. The number shows how many are waiting.
2. Choose **Pending**, **Approved by me** or **Rejected by me**.
3. Check the list: **Submitted On**, **Age** (days waiting), **Created By** and whether it is **New** or a renewal.
4. Press **Review** to open a pending certificate. In the other lists, press **View** to see it.

## Common problems

- **"You are not an approver".** Your designation is not chosen for any stage. Ask your administrator.
- **The list is empty.** Nothing is waiting at your stage now.
:::

::: section review-approve
title: Review and approve a certificate
routes: /Compliance/Approvals/{id}
minutes: 3
screenshot: review-approve.png
screenshot-phone: review-approve.phone.jpg

**What this screen is for**
The review screen (**State Approval**, **Central Approval** or **Government Approval**) shows the submitted details, read only. You write a comment and approve or reject.

1. Open the certificate with **Review** from the list, the dashboard or a notification.
2. Check the details and open each file with the eye icon. While it is at your stage, you can remove a file or upload another one.
3. Read the comments of the earlier stages. Write your own in the comments box of your stage.
4. At the **Government Approval** stage, also fill the **CHECK LIST** and the **FEE RECEIPT** number.
5. To approve, press **Approve** (more stages follow) or **Approve & Complete** (this is the last stage).
6. To refuse, press **Reject**, write the **Reason**, and press **Reject** again. It goes back to the creator.

> Careful: After a rejection, the creator resubmits and all needed stages approve again from the start.

## Common problems

- **"This certificate is not waiting for your approval".** It moved on or is at a stage you do not approve. Tap **Open its details**.
- **"Enter the reason for rejecting".** The reason is required.
:::

::: section reports
title: Use the Compliance Reports
routes: /Compliance/Reports
minutes: 2
tour: 1 > [data-help=cmp-rep-tabs] | 2 > [data-help=cmp-rep-filters] | 3 > [data-help=cmp-rep-totals] | 4 > [data-help=cmp-rep-table]
screenshot: reports.png
hotspots: 1 @ 2.6,12.7,94.8,5.4 | 2 @ 2.6,20.4,94.8,26.8 | 3 @ 2.6,49.6,94.8,3.4 | 4 @ 2.6,55.5,94.8,44.5
screenshot-phone: reports.phone.jpg
hotspots-phone: 1 @ 3.1,6.8,93.8,3.1 | 2 @ 3.1,10.8,93.8,25.8 | 3 @ 3.1,37.6,93.8,6.4 | 4 @ 3.1,44.9,93.8,55.1

**What this screen is for**
**Compliance Reports** gives five lists you can filter and download as Excel.

1. Choose a tab: **Certificate register**, **Expiry**, **Pending approvals**, **Approval turnaround** or **Renewal history**.
2. Set the filters: **Document type**, **State**, **Created by**, **Date range on**, **From** and **To**. The register also has **Status**, **Validity** and **Include old versions**. On **Expiry**, choose **Next 30 days**, **Next 60 days**, **Next 90 days** or **Already expired**.
3. Read the row count and the totals, such as **Valid**, **Expiring soon** and **Pending**.
4. Search the rows, then press **Excel** to download the list. **Copy**, **CSV**, **PDF** and **Print** also work.

> Tip: The Excel file of the register has more columns than the screen.

## Common problems

- **"Showing the first ... rows".** The report is too large. Narrow the filters.
- **The From and To dates are refused.** The From date must be before the To date.
:::

::: section notifications
title: Compliance notifications and the bell
routes: /Compliance/Notifications
minutes: 1
screenshot: notifications.png
screenshot-phone: notifications.phone.jpg

**What this screen is for**
**Compliance Notifications** lists your approval requests, decisions and expiry reminders. The bell at the top of the app counts unread Publicity and Compliance notices together.

1. Tap the bell. If you have no unread Publicity notices, it opens **Compliance Notifications**.
2. Unread notices are highlighted with a dot. Switch on **Unread only** to hide the rest.
3. Tap a notice. An approval request opens the review screen, other notices open the certificate.
4. Press **Mark all read** to clear the count.

## Common problems

- **"No notifications yet".** Nothing has happened on your certificates yet.
- **The bell opened Publicity.** Read the Publicity notices first, or open the Compliance menu and choose the notifications page.
:::

::: section document-types
title: Set up document types and specialties
routes: /Compliance/DocumentTypes
minutes: 3
screenshot: document-types.png
screenshot-phone: document-types.phone.jpg

**What this screen is for**
Administrators use **Document Types** to create each kind of certificate and choose which fields its form shows. The **Specialties** tab keeps the Specialty list.

1. Press **Add Document Type**.
2. Enter the **Name**, a **Description** and the **Default Reminder Days**.
3. Under **Fields on the certificate form**, switch on **Show** for each field the form needs, and **Required** for fields that must be filled.
4. Leave the **Status** on Active and press **Save Document Type**.
5. In the list, use the pencil to edit, the switch to deactivate or activate, and the bin to delete.
6. On the **Specialties** tab, type a **New specialty** and press **Add**. Use the pencil to rename and the switch to deactivate.

> Careful: A type already used by certificates cannot be deleted. Deactivate it instead.

## Common problems

- **Required cannot be switched on.** Switch on **Show** first.
- **Region or HQ switched on State too.** Region is chosen within a State and HQ within a Region, so they need the level above.
:::

::: section configuration
title: Choose approvers, stages and reminders
routes: /Compliance/Configuration
minutes: 3
tour: 1 > [data-help=cmp-cfg-settings] | 2 > [data-help=cmp-cfg-states] | 3 > [data-help=cmp-cfg-save] | 4 > [data-help=cmp-cfg-grid] | 5 > [data-help=cmp-cfg-grid]
screenshot: configuration.png
hotspots: 1 @ 2.6,12.7,94.8,49.3 | 2 @ 4.6,36.9,90.8,14.5 | 3 @ 2.7,53.6,94.6,8.3 | 4 @ 2.6,64.3,94.8,35.7 | 5 @ 2.6,64.3,94.8,35.7
screenshot-phone: configuration.phone.jpg
hotspots-phone: 1 @ 3.1,6.8,93.8,54.9 | 2 @ 6.9,46.3,86.2,9.6 | 3 @ 3.3,56.8,93.3,4.8 | 4 @ 3.1,62.6,93.8,37.4 | 5 @ 3.1,62.6,93.8,37.4

**What this screen is for**
Administrators use **Certificate Configuration** to choose who approves, and which approvals and reminder days each document type needs.

1. Under **Approval & notification settings**, choose the **State approver**, **Central approver**, **Government approver** and **Compliance watcher** designations. One designation may hold more than one stage.
2. Optional: under **Limit State approver to states**, tap the states the State approver covers. None selected means all states.
3. Press **Save Settings**. **Discard** undoes your changes.
4. In **Approvals and reminders by document type**, press the pencil on a type. Tick **State**, **Central** and **Government** for the approvals it needs, and set the **Reminder Days**.
5. Press the tick to save the row. Use the switch to make a type active or inactive.

> Tip: Changes apply to certificates submitted from now on. Certificates already in approval keep their route.

## Common problems

- **Submit is refused because a stage has no approver.** Choose a designation for that stage and save.
- **A type with no box ticked.** Its certificates are approved as soon as they are submitted.
:::
