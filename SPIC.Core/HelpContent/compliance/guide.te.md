---
module: compliance
title: Compliance (లైసెన్సులు మరియు సర్టిఫికెట్లు)
icon: bi-shield-check
order: 70
language: te
category: నిర్వహణ
note: కొత్త మాడ్యూల్: లైసెన్సులు, సర్టిఫికెట్లు, ఆమోదాలు, రెన్యూవల్ మరియు గడువు రిమైండర్లను ట్రాక్ చేయండి
meta-source-hash: ddb6ac0d63542c69
---

::: section overview
title: ఈ మాడ్యూల్ మీకు ఏమి చేస్తుంది
routes: 
for: 
roles: 
designations: 
kind: overview
source-hash: 98479005282cdeb8
confidence: ok

ప్రతి లైసెన్సు, సర్టిఫికెట్‌ను (ఉదాహరణకు AV Van License లేదా ఒక ఇన్సూరెన్స్ సర్టిఫికెట్) ఒకే చోట ఉంచండి. తేదీలు, ఫైల్‌తో దాన్ని చేర్చి, ఆమోదం పొంది, గడువు ముగిసే ముందు రెన్యూ చేయండి. గడువు తేదీ దగ్గర పడినప్పుడు యాప్ మీకు గుర్తు చేస్తుంది.

- record | icon: bi-file-earmark-plus | color: #0b6b3a
  title: సర్టిఫికెట్ చేర్చండి
  text: డాక్యుమెంట్ రకం ఎంచుకుని, తేదీలు నింపి, ఫైల్ అప్‌లోడ్ చేయండి.
- approve | icon: bi-shield-check | color: #d97706
  title: మూడు వరకు ఆమోదాలు
  text: State, Central, Government ఆమోదించేవారు చెక్ చేస్తారు. ఆ రకానికి అవసరమైన దశలు మాత్రమే.
- renew | icon: bi-arrow-repeat | color: #2563eb
  title: రిమైండర్లు మరియు రెన్యూవల్
  text: గడువుకు ముందు రిమైండర్ వస్తుంది. రెన్యూ చేస్తే, కొత్త వెర్షన్ కూడా అవే ఆమోదాల ద్వారా వెళ్తుంది.
:::

::: section flow
title: ఒక సర్టిఫికెట్ ఎలా ముందుకు వెళ్తుంది, ఎవరు పని చేస్తారు
routes: 
for: 
roles: 
designations: 
kind: flow
source-hash: bf8bfbaacc21b6b0
confidence: ok

ప్రతి వరుస ఒక వ్యక్తి, ప్రతి బాక్స్ ఒక దశ. ఒక డాక్యుమెంట్ రకానికి ఏదైనా దశ అవసరం లేకపోతే, సర్టిఫికెట్ నేరుగా తర్వాతి దశకు వెళ్తుంది. ఒక దశలో ఏం జరుగుతుందో చూడడానికి దాన్ని నొక్కండి.

- creator | type: lane | color: #0b6b3a
  title: క్రియేటర్
  sub: సర్టిఫికెట్లు చేర్చి రెన్యూ చేసేవారు
- state | type: lane | color: #0d9488
  title: State ఆమోదించేవారు
  sub: మొదటి చెక్
- central | type: lane | color: #2563eb
  title: Central ఆమోదించేవారు
  sub: హెడ్ ఆఫీస్
- government | type: lane | color: #7c3aed
  title: Government ఆమోదించేవారు
  sub: చివరి దశ
- create | lane: creator | col: 1 | icon: bi-pencil-square | color: #64748b | next: state-check | screen: add-certificate
  title: చేర్చి సబ్మిట్ చేయడం
  status: Draft
  text: ఫారం నింపి **Submit Document** నొక్కండి. **Save as draft** నొక్కితే అది మీకు మాత్రమే సేవ్ అవుతుంది.
- state-check | lane: state | col: 2 | icon: bi-geo-alt | color: #d97706 | next: central-check | return: create | screen: review-approve
  title: State ఆమోదం
  status: Pending State
  text: State ఆమోదించేవారు వివరాలు, ఫైల్ చెక్ చేసి, కామెంట్ రాసి, ఆమోదిస్తారు లేదా తిరస్కరిస్తారు.
- central-check | lane: central | col: 3 | icon: bi-building | color: #d97706 | next: government-check | return: create | screen: review-approve
  title: Central ఆమోదం
  status: Pending Central
  text: తర్వాత హెడ్ ఆఫీస్‌లో Central ఆమోదించేవారు చెక్ చేస్తారు.
- government-check | lane: government | col: 4 | icon: bi-bank | color: #d97706 | next: approved | return: create | screen: review-approve
  title: Government ఆమోదం
  status: Pending Government
  text: Government ఆమోదించేవారు **CHECK LIST** మరియు **FEE RECEIPT** నంబర్ కూడా నింపుతారు.
- approved | lane: creator | col: 5 | icon: bi-patch-check | color: #16a34a | next: renew | screen: certificate-details
  title: ఆమోదం పొందింది
  status: Approved
  text: చివరిగా అవసరమైన ఆమోదించేవారు **Approve & Complete** నొక్కుతారు. ఇక గడువు తేదీ వరకు సర్టిఫికెట్ చెల్లుతుంది.
- renew | lane: creator | col: 6 | icon: bi-arrow-repeat | color: #2563eb | screen: renew-certificate
  title: రిమైండర్ మరియు రెన్యూవల్
  status: Expiring soon
  text: గడువు తేదీ దగ్గర పడినప్పుడు రిమైండర్ వస్తుంది. **Renew** నొక్కి, కొత్త తేదీలు, ఫైల్ చేర్చి సబ్మిట్ చేయండి. కొత్త వెర్షన్ కూడా అవే ఆమోదాల ద్వారా వెళ్తుంది.
- rejected | lane: creator | col: 3 | icon: bi-x-octagon | color: #dc2626 | kind: exception | from: state-check | to: create | screen: resubmit-rejected
  title: తిరస్కరించి వెనక్కి పంపారు
  status: Rejected
  text: ఏ ఆమోదించేవారైనా కారణం చెప్పి తిరస్కరించవచ్చు. అది క్రియేటర్‌కు తిరిగి వస్తుంది. వారు సరిచేసి **Resubmit Document** నొక్కుతారు. ఆమోదం మళ్లీ మొదటి దశ నుంచి మొదలవుతుంది.
:::

::: section statuses
title: మీరు చూసే అన్ని స్టేటస్‌లు
routes: 
for: 
roles: 
designations: 
kind: statuses
source-hash: 39554ce09d1e3496
confidence: ok

- draft | color: #64748b
  label: Draft
  text: సేవ్ అయింది కానీ పంపలేదు. క్రియేటర్ మాత్రమే చూడగలరు, మార్చగలరు.
- pending-state | color: #d97706
  label: Pending State
  text: State ఆమోదించేవారి కోసం వేచి ఉంది.
- pending-central | color: #d97706
  label: Pending Central
  text: Central ఆమోదించేవారి కోసం వేచి ఉంది.
- pending-government | color: #d97706
  label: Pending Government
  text: Government ఆమోదించేవారి కోసం వేచి ఉంది.
- approved | color: #16a34a
  label: Approved
  text: అవసరమైన అన్ని ఆమోదాలు పూర్తయ్యాయి.
- rejected | color: #dc2626
  label: Rejected
  text: కారణంతో క్రియేటర్‌కు వెనక్కి పంపారు. సరిచేసి మళ్లీ సబ్మిట్ చేయండి.
- valid | color: #16a34a
  label: Valid
  text: ఆమోదం పొందింది, గడువు తేదీ ఇంకా దూరంగా ఉంది.
- expiring | color: #f59e0b
  label: Expiring soon
  text: గడువు తేదీ రిమైండర్ రోజుల లోపలికి వచ్చింది. ఇప్పుడే రెన్యూవల్ మొదలుపెట్టండి.
- expired | color: #b91c1c
  label: Expired
  text: గడువు తేదీ దాటిపోయింది. వీలైనంత త్వరగా రెన్యూ చేయండి.
- superseded | color: #475569
  label: Superseded
  text: పాత వెర్షన్. ఆమోదం పొందిన కొత్త వెర్షన్ దీని స్థానంలోకి వచ్చింది.
:::

::: section roles
title: ఎవరు ఏమి చేస్తారు
routes: 
for: 
roles: 
designations: 
kind: roles
source-hash: e2d9062904850220
confidence: ok

మీ కార్డ్ హైలైట్ అవుతుంది. మీ డెసిగ్నేషన్‌కు అనుమతి ఉన్న స్క్రీన్‌లు మాత్రమే మీకు కనిపిస్తాయి.

- creator | color: #0b6b3a
  title: సర్టిఫికెట్ క్రియేటర్
  - సర్టిఫికెట్లు చేర్చి ఫైల్స్ అప్‌లోడ్ చేయడం
  - తిరస్కరించిన సర్టిఫికెట్లను సరిచేసి మళ్లీ సబ్మిట్ చేయడం
  - గడువు ముగిసే ముందు సర్టిఫికెట్లను రెన్యూ చేయడం
- approvers | color: #d97706
  title: State, Central, Government ఆమోదించేవారు
  - మీ దశలో వేచి ఉన్న సర్టిఫికెట్లను చెక్ చేయడం
  - ఆమోదించడం, లేదా కారణంతో తిరస్కరించడం
  - మీ దశలో ఉన్నప్పుడు ఫైల్స్ చేర్చడం లేదా తీసేయడం
- watcher | color: #2563eb
  title: Compliance watcher (మేనేజ్‌మెంట్)
  - అన్ని రాష్ట్రాల అన్ని సర్టిఫికెట్లను చూడడం
  - డాష్‌బోర్డ్, రిపోర్టులు చదవడం
  - అన్ని నోటిఫికేషన్లు అందుకోవడం
- admin | color: #374151 | roles: Admin, SuperAdmin
  title: Compliance అడ్మినిస్ట్రేటర్
  - డాక్యుమెంట్ రకాలు సృష్టించి వాటి ఫీల్డ్‌లు ఎంచుకోవడం
  - ఆమోదించే డెసిగ్నేషన్లు, దశలు ఎంచుకోవడం
  - రిమైండర్ రోజులు సెట్ చేయడం
:::

::: section faq
title: సమస్యలు మరియు సమాధానాలు
routes: 
for: 
roles: 
designations: 
kind: faq
source-hash: a84d00719485615d
confidence: ok

- rejected-what-now | popular: true
  q: నా సర్టిఫికెట్ తిరస్కరించారు. ఇప్పుడు ఏం చేయాలి?
  a: దాన్ని తెరిచి ఎరుపు బాక్స్‌లోని కారణం చదవండి. **Edit & Resubmit** నొక్కి, సరిచేసి, **Resubmit Document** నొక్కండి. ఆమోదం మళ్లీ మొదటి దశ నుంచి మొదలవుతుంది.
- renew-missing | popular: true
  q: నా సర్టిఫికెట్‌పై Renew కనిపించడం లేదు
  a: **Renew** ప్రస్తుత, **Approved** వెర్షన్‌పై మాత్రమే కనిపిస్తుంది, అది కూడా ఇంకో రెన్యూవల్ తెరిచి లేనప్పుడు మాత్రమే. సర్టిఫికెట్లపై మీకు Entry హక్కు కూడా ఉండాలి.
- not-approver
  q: Approvals పేజీ "You are not an approver" అని చూపిస్తోంది
  a: **Certificate Configuration** పేజీలో మీ డెసిగ్నేషన్‌ను ఆమోదించేవారిగా ఎంచుకోలేదు. మీ అడ్మినిస్ట్రేటర్‌ను అడగండి.
- submit-refused
  q: Submit Document ఒక మెసేజ్ చూపిస్తుంది, పంపడం లేదు
  a: తప్పనిసరి ఫీల్డ్ ఖాళీగా ఉండవచ్చు, ఫైల్ చాలా పెద్దది కావచ్చు, లేదా అవసరమైన ఆమోద దశకు ఇంకా ఆమోదించేవారు లేకపోవచ్చు. మెసేజ్ చదివి, సరిచేసి, మళ్లీ **Submit Document** నొక్కండి.
- old-version
  q: లిస్ట్‌లో పాత వెర్షన్ ఎందుకు కనిపిస్తోంది?
  a: **Current only** టిక్ చేసి ఉన్నప్పుడు మాత్రమే ప్రస్తుత వెర్షన్లు మాత్రమే కనిపిస్తాయి. పాత వెర్షన్లు కూడా చూడడానికి టిక్ తీసేయండి.
:::

::: section dashboard
title: Compliance Dashboard చదవడం
routes: /Compliance/Dashboard, /Compliance
for: 
roles: 
designations: 
screenshot: dashboard.png
hotspots: 1 @ 2.6,12.7,94.8,5 | 2 @ 2.6,20.1,94.8,11.2 | 3 @ 2.6,33.7,94.8,16 | 4 @ 2.6,77.2,94.8,22.8 | 5 @ -
screenshot-phone: dashboard.phone.jpg
hotspots-phone: 1 @ 3.1,10.2,93.8,4.2 | 2 @ 3.1,15.4,93.8,15.4 | 3 @ 3.1,31.7,93.8,22.7 | 4 @ 3.1,80.2,93.8,19.8 | 5 @ -
tour: 1 > [data-help=cmp-dash-views] | 2 > [data-help=cmp-dash-filters] | 3 > [data-help=cmp-dash-kpis] | 4 > [data-help=cmp-dash-charts] | 5 > [data-help=cmp-dash-list]
minutes: 2
source-hash: 4600bb4e0a6c37cd
confidence: ok

**ఈ స్క్రీన్ దేనికి**
**Compliance Dashboard** ఎన్ని సర్టిఫికెట్లు చెల్లుతున్నాయి, గడువు దగ్గర పడుతున్నాయి, వేచి ఉన్నాయి, మీరు దేనిపై పని చేయాలి అనేది చూపిస్తుంది. ఇందులో మూడు వ్యూలు ఉన్నాయి: క్రియేటర్లకు **My documents**, ఆమోదించేవారికి **Approvals**, watcher మరియు అడ్మినిస్ట్రేటర్లకు **Management**.

1. ఒకటి కంటే ఎక్కువ వ్యూలు కనిపిస్తే, పైన **My documents**, **Approvals** లేదా **Management** ఎంచుకోండి.
2. సంఖ్యలను తగ్గించడానికి ఒక **State** లేదా **Document type** ఎంచుకోండి. **Approvals** వ్యూలో **Validity** కనిపించదు. అన్నీ మళ్లీ చూడడానికి **Clear filters** నొక్కండి.
3. **Valid**, **Expiring soon**, **Expired**, **Pending approval** వంటి కార్డ్‌లు చదవండి. ఒక కార్డ్ నొక్కితే దానికి సంబంధించిన లిస్ట్ తెరుచుకుంటుంది.
4. **Certificate Health** చెల్లుబాటులో ఉన్న సర్టిఫికెట్ల శాతం చూపిస్తుంది. **Validity Trend** వచ్చే 6 నెలల్లో ప్రతి నెల ఎన్ని గడువు ముగుస్తాయో చూపిస్తుంది.
5. కింద **Needs my attention** (లేదా **Certificates requiring attention**) గడువు ముగిసిన, ముగియబోతున్న, వెనక్కి వచ్చిన సర్టిఫికెట్లను చూపిస్తుంది. **Approvals** వ్యూలో **Waiting for my approval** మీ క్యూను **Review** బటన్‌తో చూపిస్తుంది.

> Tip: **Management** వ్యూలో **Approval pipeline** మరియు **State-wise status** టేబుల్ కూడా కనిపిస్తాయి.

## సాధారణ సమస్యలు

- **డాష్‌బోర్డ్‌లో ఒకే ఒక వ్యూ కనిపిస్తోంది.** మీ డెసిగ్నేషన్‌కు అనుమతి ఉన్న వ్యూలు మాత్రమే కనిపిస్తాయి.
- **అన్ని సంఖ్యలు సున్నాగా ఉన్నాయి.** మీ ఫిల్టర్లు మరీ సన్నగా ఉండవచ్చు. **Clear filters** నొక్కండి.
:::

::: section add-certificate
title: కొత్త సర్టిఫికెట్ చేర్చడం
routes: /Compliance/Certificates
for: ComplianceCertificates.Entry
roles: 
designations: 
screenshot: add-certificate.png
hotspots: 1 @ 4.6,14.9,44.7,9.9 | 2 @ 2.6,12.7,48.7,21.2 | 3 @ 2.6,12.7,48.7,21.2 | 4 @ 4.6,26.8,44.7,4.8 | 5 @ 53.1,12.7,44.2,87.3
screenshot-phone: add-certificate.phone.jpg
hotspots-phone: 1 @ 6.9,8.2,86.2,5.7 | 2 @ 3.1,7.2,93.8,12 | 3 @ 3.1,7.2,93.8,12 | 4 @ 6.9,15.1,86.2,3 | 5 @ 3.1,20.5,93.8,52.6
tour: 1 > [data-help=cmp-cert-type] | 2 > [data-help=cmp-cert-form] | 3 > [data-help=cmp-cert-form] | 4 > [data-help=cmp-cert-actions] | 5 > [data-help=cmp-cert-recent]
minutes: 3
source-hash: 8ba954900248cbbd
confidence: ok

**ఈ స్క్రీన్ దేనికి**
**Certificates** పేజీలోని **Add New Document / Request** ఫారంతో ఒక లైసెన్సు లేదా సర్టిఫికెట్ నమోదు చేసి ఆమోదానికి పంపండి.

1. **Document / Application Type**‌లో రకం ఎంచుకోండి. ఫారం మారి, ఈ రకానికి అవసరమైన ఫీల్డ్‌లు మాత్రమే చూపిస్తుంది. తప్పనిసరి ఫీల్డ్‌కు ఎరుపు నక్షత్రం ఉంటుంది.
2. ఫీల్డ్‌లు నింపండి, ఉదాహరణకు **State**, **Region**, **HQ**, **Entity (dealer)**, **Specialty**, **Date of Issue**, **Date of Expiry**, **Reminder Days**. ముందు State, తర్వాత Region, తర్వాత HQ ఎంచుకోండి.
3. **Upload Doc** కింద **Upload A File** నొక్కండి లేదా ఫైల్‌ను బాక్స్‌లోకి లాగి వదలండి. అవసరమైతే **Remarks / Notes** చేర్చండి.
4. ఆమోదానికి పంపడానికి **Submit Document** నొక్కండి, లేదా తర్వాత పూర్తి చేయడానికి **Save as draft** నొక్కండి. **Clear Form** ఫారంను ఖాళీ చేస్తుంది.
5. మీ కొత్త రికార్డ్ కుడి వైపు **Submitted Records & Status** కింద కనిపిస్తుంది. దాన్ని ఫాలో చేయడానికి **Details** నొక్కండి.

> Tip: ఆ రకానికి ఆమోదం అవసరం లేకపోతే, సబ్మిట్ చేసిన వెంటనే సర్టిఫికెట్ ఆమోదం పొందుతుంది.

## ఫీల్డ్‌ల వివరణ

| ఫీల్డ్ | ఏమి నింపాలి |
|---|---|
| **Document / Application Type** | సర్టిఫికెట్ రకం. తప్పనిసరి. |
| **Entity (dealer)** | డీలర్ పేరు లేదా కోడ్ టైప్ చేసి లిస్ట్ నుంచి ఎంచుకోండి. |
| **Date of Expiry** | చెల్లుబాటు అయ్యే చివరి రోజు. రిమైండర్లు ఈ తేదీ నుంచి వెనక్కి లెక్కిస్తారు. |
| **Reminder Days** | గడువుకు ఎన్ని రోజుల ముందు రిమైండర్ మొదలవ్వాలి. |
| **Upload Doc** | PDF, JPG, PNG, WEBP, DOC లేదా DOCX, ఒక్కొక్కటి 10 MB వరకు. |

## సాధారణ సమస్యలు

- **నాకు ఫారం కనిపించడం లేదు.** చేర్చడానికి సర్టిఫికెట్లపై Entry హక్కు కావాలి. మీ అడ్మినిస్ట్రేటర్‌ను అడగండి.
- **ఫైల్‌ను తిరస్కరించింది.** లిస్ట్‌లోని ఫైల్ రకాలలో ఒకటి, 10 MB వరకు, వాడండి.
- **అప్‌లోడ్ లేదా సబ్మిట్ విఫలమైంది.** మీ పని డ్రాఫ్ట్‌గా సేవ్ అయి ఉంటుంది. మళ్లీ **Submit Document** నొక్కండి.
:::

::: section certificate-list
title: సర్టిఫికెట్లు వెతకడం మరియు నిర్వహించడం
routes: /Compliance/Certificates
for: 
roles: 
designations: 
screenshot: certificate-list.png
screenshot-phone: certificate-list.phone.jpg
minutes: 2
source-hash: 568b8338a58219ee
confidence: ok

**ఈ స్క్రీన్ దేనికి**
ఫారం కింద, **Certificates** పేజీ మీరు చూడగలిగే అన్ని సర్టిఫికెట్లను వాటి తేదీలు, ఫైల్, స్టేటస్‌తో చూపిస్తుంది.

1. ఫిల్టర్లు వాడండి: **Document type**, **State**, **Status**, **Validity**.
2. **Current only** పాత వెర్షన్లను దాచుతుంది. **Mine** మీరు చేర్చిన సర్టిఫికెట్లను మాత్రమే చూపిస్తుంది.
3. **Status** కాలమ్‌లో ఆమోద స్టేటస్ చూడండి. ఆమోదం పొందినవాటికి **Valid**, **Expiring soon** లేదా **Expired** కూడా కనిపిస్తుంది.
4. ఫైల్ తెరవడానికి **Uploaded Doc**‌లోని ఫైల్ పేరు నొక్కండి.
5. వివరాలు తెరవడానికి **View** నొక్కండి. **Draft** లేదా **Rejected** సర్టిఫికెట్ మార్చడానికి **Edit** నొక్కండి.
6. మరిన్ని ఆప్షన్ల కోసం మూడు చుక్కలు నొక్కండి: **Renew**, **History**, **Delete draft**.

> Careful: **Delete draft** డ్రాఫ్ట్‌ను, దాని ఫైల్స్‌ను తొలగిస్తుంది. దాన్ని తిరిగి తేలేరు.

## సాధారణ సమస్యలు

- **"No certificates match these filters" అని వస్తోంది.** **Clear filters** నొక్కండి.
- **Edit బటన్ కనిపించడం లేదు.** **Draft** లేదా **Rejected** సర్టిఫికెట్‌ను క్రియేటర్ మాత్రమే మార్చగలరు. ఇతరులు చూడగలరు మాత్రమే.
:::

::: section certificate-details
title: ఒక సర్టిఫికెట్ వివరాలు చూడడం
routes: /Compliance/Certificates/{id}
for: 
roles: 
designations: 
screenshot: certificate-details.png
screenshot-phone: certificate-details.phone.jpg
minutes: 2
source-hash: 941cdf1fa985d8d6
confidence: ok

**ఈ స్క్రీన్ దేనికి**
**Certificate Details** స్క్రీన్ ఒక సర్టిఫికెట్ గురించి అన్నీ చూపిస్తుంది: దాని స్టేటస్, ఆమోదాల్లో అది ఎక్కడ ఉంది, దాని ఫైల్స్, గత వెర్షన్లన్నీ.

1. లిస్ట్‌లో **View** లేదా రికార్డ్ కార్డ్‌పై **Details** ద్వారా ఒక సర్టిఫికెట్ తెరవండి.
2. పైన స్టేటస్, చెల్లుబాటు, ఇంకా ఎన్ని రోజులు మిగిలాయి (లేదా ఎన్ని రోజులు ఆలస్యం) చూడండి.
3. **Approval progress** ఆ రకానికి అవసరమైన ప్రతి దశను, ఏవి పూర్తయ్యాయో చూపిస్తుంది.
4. **Details** తేదీలు, ప్రాంతం చూపిస్తుంది. **Files** అప్‌లోడ్ చేసిన ఫైల్స్‌ను చూపిస్తుంది: తెరవడానికి ఒకటి నొక్కండి.
5. **Approver comments** ప్రతి ఆమోదించేవారు రాసింది చూపిస్తుంది. Government దశలో **Check list** మరియు **Fee receipt no** కూడా కనిపిస్తాయి.
6. **Version history** అన్ని వెర్షన్లను (మొదటి జారీ మరియు రెన్యూవల్స్) చూపిస్తుంది. **Activity** ప్రతి దశను సమయం, వ్యక్తితో చూపిస్తుంది.
7. కింద బటన్లు కనిపిస్తే వాడండి: **Edit draft**, **Edit & Resubmit**, **Renew**, **Delete draft**, లేదా ఆమోదించేవారికి **Review**.

## సాధారణ సమస్యలు

- **నాకు "Earlier version" అని కనిపిస్తోంది.** ఈ వెర్షన్ స్థానంలో కొత్తది వచ్చింది. **Go to the current version** నొక్కండి.
- **"Could not load this certificate" అని వస్తోంది.** మీ రాష్ట్రానికి లేదా డెసిగ్నేషన్‌కు అది కనిపించకపోవచ్చు.
:::

::: section resubmit-rejected
title: తిరస్కరించిన సర్టిఫికెట్‌ను సరిచేసి మళ్లీ సబ్మిట్ చేయడం
routes: /Compliance/Certificates, /Compliance/Certificates/{id}
for: 
roles: 
designations: 
minutes: 2
source-hash: adf7ef63fee128e4
confidence: ok

**ఈ స్క్రీన్ దేనికి**
ఆమోదించేవారు మీ సర్టిఫికెట్‌ను తిరస్కరిస్తే, అది కారణంతో, ఒక నోటిఫికేషన్‌తో మీకు తిరిగి వస్తుంది. మీరు దాన్ని సరిచేసి మళ్లీ పంపండి.

1. నోటిఫికేషన్ తెరవండి, లేదా **Rejected** స్టేటస్ ఉన్న సర్టిఫికెట్ వెతకండి.
2. ఎరుపు **Rejected at** బాక్స్ చదవండి. అది దశను, కారణాన్ని చూపిస్తుంది.
3. **Edit & Resubmit** (వివరాల పేజీలో) లేదా **Edit** (లిస్ట్‌లో) నొక్కండి. మీ డేటాతో ఫారం తెరుచుకుంటుంది.
4. ఫీల్డ్‌లు సరిచేయండి. తప్పు ఫైల్‌ను డస్ట్‌బిన్ ఐకాన్‌తో తీసేసి, సరైనది అప్‌లోడ్ చేయండి.
5. **Resubmit Document** నొక్కండి. ఆమోదం మళ్లీ మొదటి దశ నుంచి మొదలవుతుంది.

## సాధారణ సమస్యలు

- **నేను సర్టిఫికెట్‌ను మార్చలేకపోతున్నాను.** తిరస్కరించిన సర్టిఫికెట్‌ను దాని క్రియేటర్ మాత్రమే మార్చగలరు.
:::

::: section renew-certificate
title: గడువు ముగిసే ముందు సర్టిఫికెట్ రెన్యూ చేయడం
routes: /Compliance/Certificates, /Compliance/Certificates/{id}
for: ComplianceCertificates.Entry
roles: 
designations: 
minutes: 2
source-hash: ab8cb9581d517e29
confidence: ok

**ఈ స్క్రీన్ దేనికి**
రెన్యూ చేస్తే ఆమోదం పొందిన సర్టిఫికెట్‌కు కొత్త వెర్షన్ తయారవుతుంది. రెన్యూవల్‌కు పూర్తి ఆమోదం వచ్చే వరకు పాత వెర్షనే చెల్లుతుంది.

1. సర్టిఫికెట్ వెతకండి. **Expiring soon** మరియు **Expired** సర్టిఫికెట్లు డాష్‌బోర్డ్‌లో కూడా కనిపిస్తాయి.
2. వివరాల పేజీలో **Renew** నొక్కండి, లేదా లిస్ట్‌లో మూడు చుక్కలు నొక్కి **Renew** ఎంచుకోండి.
3. రకం, ప్రాంతం, entity, specialty ముందే నింపి ఫారం తెరుచుకుంటుంది. ఒక పసుపు బాక్స్ **Renewal of** మరియు గత గడువు తేదీని చూపిస్తుంది.
4. కొత్త **Date of Issue** మరియు **Date of Expiry** నింపి, కొత్త సర్టిఫికెట్ ఫైల్ అప్‌లోడ్ చేయండి.
5. **Submit Document** నొక్కండి. రెన్యూవల్ కూడా ముందులాగే అవే ఆమోదాల ద్వారా వెళ్తుంది.

> Tip: రెన్యూవల్‌కు ఆమోదం వచ్చాక, అదే ప్రస్తుత వెర్షన్ అవుతుంది, పాతది **Superseded** అని కనిపిస్తుంది.

## సాధారణ సమస్యలు

- **Renew బటన్ కనిపించడం లేదు.** ఇప్పటికే ఒక రెన్యూవల్ తెరిచి ఉండవచ్చు, లేదా ఇది ప్రస్తుత ఆమోదం పొందిన వెర్షన్ కాకపోవచ్చు.
- **పొరపాటున రెన్యూవల్ మొదలుపెట్టాను.** దాన్ని తెరిచి **Delete draft** వాడండి.
:::

::: section approvals-list
title: నా ఆమోదం కోసం వేచి ఉన్న సర్టిఫికెట్లు చూడడం
routes: /Compliance/Approvals
for: 
roles: 
designations: 
screenshot: approvals-list.png
hotspots: 1 @ 2.7,12.8,94.6,5.4 | 2 @ 4.2,19.8,32,5 | 3 @ 2.6,12.7,94.8,49.7 | 4 @ 2.6,12.7,94.8,49.7
screenshot-phone: approvals-list.phone.jpg
hotspots-phone: 1 @ 3.3,8,93.3,3.7 | 2 @ 7.4,12.9,85.1,6.6 | 3 @ 3.1,8,93.8,84.2 | 4 @ 3.1,8,93.8,84.2
tour: 1 > [data-help=cmp-appr-tabs] | 2 > [data-help=cmp-appr-buckets] | 3 > [data-help=cmp-appr-list] | 4 > [data-help=cmp-appr-list]
minutes: 2
source-hash: 32fd3b12b880690d
confidence: ok

**ఈ స్క్రీన్ దేనికి**
**Approvals** పేజీ మీ దశలో వేచి ఉన్న సర్టిఫికెట్లను, మీరు ఆమోదించినవి లేదా తిరస్కరించినవాటిని చూపిస్తుంది.

1. మీ దశ ట్యాబ్ ఎంచుకోండి: **State**, **Central** లేదా **Government**. మీ డెసిగ్నేషన్ ఆమోదించే దశలు మాత్రమే కనిపిస్తాయి. ఎన్ని వేచి ఉన్నాయో సంఖ్య చూపిస్తుంది.
2. **Pending**, **Approved by me** లేదా **Rejected by me** ఎంచుకోండి.
3. లిస్ట్ చెక్ చేయండి: **Submitted On**, **Age** (వేచి ఉన్న రోజులు), **Created By**, అది **New** లేదా రెన్యూవలా అని.
4. వేచి ఉన్న సర్టిఫికెట్ తెరవడానికి **Review** నొక్కండి. ఇతర లిస్ట్‌లలో చూడడానికి **View** నొక్కండి.

## సాధారణ సమస్యలు

- **"You are not an approver" అని వస్తోంది.** మీ డెసిగ్నేషన్‌ను ఏ దశకూ ఎంచుకోలేదు. మీ అడ్మినిస్ట్రేటర్‌ను అడగండి.
- **లిస్ట్ ఖాళీగా ఉంది.** ఇప్పుడు మీ దశలో ఏదీ వేచి లేదు.
:::

::: section review-approve
title: ఒక సర్టిఫికెట్‌ను రివ్యూ చేసి ఆమోదించడం
routes: /Compliance/Approvals/{id}
for: 
roles: 
designations: 
screenshot: review-approve.png
screenshot-phone: review-approve.phone.jpg
minutes: 3
source-hash: 5da56afd65ae8a55
confidence: ok

**ఈ స్క్రీన్ దేనికి**
రివ్యూ స్క్రీన్ (**State Approval**, **Central Approval** లేదా **Government Approval**) సబ్మిట్ చేసిన వివరాలను చదవడానికి మాత్రమే చూపిస్తుంది. మీరు కామెంట్ రాసి ఆమోదిస్తారు లేదా తిరస్కరిస్తారు.

1. లిస్ట్, డాష్‌బోర్డ్ లేదా ఒక నోటిఫికేషన్ నుంచి **Review** ద్వారా సర్టిఫికెట్ తెరవండి.
2. వివరాలు చెక్ చేసి, కంటి ఐకాన్‌తో ప్రతి ఫైల్ తెరిచి చూడండి. మీ దశలో ఉన్నప్పుడు ఒక ఫైల్ తీసేయవచ్చు లేదా ఇంకోటి అప్‌లోడ్ చేయవచ్చు.
3. గత దశల కామెంట్లు చదవండి. మీ దశ కామెంట్ బాక్స్‌లో మీ కామెంట్ రాయండి.
4. **Government Approval** దశలో **CHECK LIST** మరియు **FEE RECEIPT** నంబర్ కూడా నింపండి.
5. ఆమోదించడానికి **Approve** (ఇంకా దశలు ఉన్నాయి) లేదా **Approve & Complete** (ఇదే చివరి దశ) నొక్కండి.
6. తిరస్కరించడానికి **Reject** నొక్కి, **Reason** రాసి, మళ్లీ **Reject** నొక్కండి. అది క్రియేటర్‌కు వెనక్కి వెళ్తుంది.

> Careful: తిరస్కరించిన తర్వాత, క్రియేటర్ మళ్లీ సబ్మిట్ చేస్తారు, అవసరమైన అన్ని దశలు మొదటి నుంచి మళ్లీ ఆమోదించాలి.

## సాధారణ సమస్యలు

- **"This certificate is not waiting for your approval" అని వస్తోంది.** అది ముందుకు వెళ్లి ఉండవచ్చు లేదా మీరు ఆమోదించని దశలో ఉండవచ్చు. **Open its details** నొక్కండి.
- **"Enter the reason for rejecting" అని వస్తోంది.** కారణం తప్పనిసరి.
:::

::: section reports
title: Compliance Reports వాడడం
routes: /Compliance/Reports
for: 
roles: 
designations: 
screenshot: reports.png
hotspots: 1 @ 2.6,12.7,94.8,5.4 | 2 @ 2.6,20.4,94.8,26.8 | 3 @ 2.6,49.6,94.8,3.4 | 4 @ 2.6,55.5,94.8,44.5
screenshot-phone: reports.phone.jpg
hotspots-phone: 1 @ 3.1,6.8,93.8,3.1 | 2 @ 3.1,10.8,93.8,25.8 | 3 @ 3.1,37.6,93.8,6.4 | 4 @ 3.1,44.9,93.8,55.1
tour: 1 > [data-help=cmp-rep-tabs] | 2 > [data-help=cmp-rep-filters] | 3 > [data-help=cmp-rep-totals] | 4 > [data-help=cmp-rep-table]
minutes: 2
source-hash: 9a950a4404e3b55c
confidence: ok

**ఈ స్క్రీన్ దేనికి**
**Compliance Reports** ఐదు లిస్ట్‌లు ఇస్తుంది. వాటిని ఫిల్టర్ చేసి Excel‌గా డౌన్‌లోడ్ చేయవచ్చు.

1. ఒక ట్యాబ్ ఎంచుకోండి: **Certificate register**, **Expiry**, **Pending approvals**, **Approval turnaround** లేదా **Renewal history**.
2. ఫిల్టర్లు సెట్ చేయండి: **Document type**, **State**, **Created by**, **Date range on**, **From**, **To**. Register‌లో **Status**, **Validity**, **Include old versions** కూడా ఉన్నాయి. **Expiry**‌లో **Next 30 days**, **Next 60 days**, **Next 90 days** లేదా **Already expired** ఎంచుకోండి.
3. వరుసల సంఖ్య, **Valid**, **Expiring soon**, **Pending** వంటి మొత్తాలు చదవండి.
4. వరుసల్లో వెతికి, లిస్ట్ డౌన్‌లోడ్ చేయడానికి **Excel** నొక్కండి. **Copy**, **CSV**, **PDF**, **Print** కూడా పని చేస్తాయి.

> Tip: Register యొక్క Excel ఫైల్‌లో స్క్రీన్ కంటే ఎక్కువ కాలమ్‌లు ఉంటాయి.

## సాధారణ సమస్యలు

- **"Showing the first ... rows" అని వస్తోంది.** రిపోర్ట్ చాలా పెద్దది. ఫిల్టర్లు తగ్గించండి.
- **From మరియు To తేదీలను తిరస్కరిస్తోంది.** From తేదీ To తేదీ కంటే ముందు ఉండాలి.
:::

::: section notifications
title: Compliance నోటిఫికేషన్లు మరియు బెల్
routes: /Compliance/Notifications
for: 
roles: 
designations: 
screenshot: notifications.png
screenshot-phone: notifications.phone.jpg
minutes: 1
source-hash: 70db8804e05b9e8d
confidence: ok

**ఈ స్క్రీన్ దేనికి**
**Compliance Notifications** మీ ఆమోద అభ్యర్థనలు, నిర్ణయాలు, గడువు రిమైండర్లను చూపిస్తుంది. యాప్ పైన ఉన్న బెల్, చదవని Publicity మరియు Compliance నోటిఫికేషన్లను కలిపి లెక్కిస్తుంది.

1. బెల్ నొక్కండి. చదవని Publicity నోటిఫికేషన్లు లేకపోతే అది **Compliance Notifications** తెరుస్తుంది.
2. చదవని నోటిఫికేషన్లు ఒక చుక్కతో హైలైట్ అవుతాయి. మిగతావి దాచడానికి **Unread only** ఆన్ చేయండి.
3. ఒక నోటిఫికేషన్ నొక్కండి. ఆమోద అభ్యర్థన రివ్యూ స్క్రీన్ తెరుస్తుంది, ఇతర నోటిఫికేషన్లు సర్టిఫికెట్ తెరుస్తాయి.
4. సంఖ్యను క్లియర్ చేయడానికి **Mark all read** నొక్కండి.

## సాధారణ సమస్యలు

- **"No notifications yet" అని వస్తోంది.** మీ సర్టిఫికెట్లపై ఇంకా ఏమీ జరగలేదు.
- **బెల్ Publicity తెరిచింది.** ముందుగా Publicity నోటిఫికేషన్లు చదవండి, లేదా Compliance మెనూ తెరిచి నోటిఫికేషన్ల పేజీ ఎంచుకోండి.
:::

::: section document-types
title: డాక్యుమెంట్ రకాలు మరియు specialty‌లు సెట్ చేయడం
routes: /Compliance/DocumentTypes
for: 
roles: 
designations: 
screenshot: document-types.png
screenshot-phone: document-types.phone.jpg
minutes: 3
source-hash: 2839cfd923f0448a
confidence: ok

**ఈ స్క్రీన్ దేనికి**
అడ్మినిస్ట్రేటర్లు **Document Types** ద్వారా ప్రతి రకం సర్టిఫికెట్‌ను సృష్టించి, దాని ఫారం ఏ ఫీల్డ్‌లు చూపించాలో ఎంచుకుంటారు. **Specialties** ట్యాబ్ Specialty లిస్ట్‌ను ఉంచుతుంది.

1. **Add Document Type** నొక్కండి.
2. **Name**, ఒక **Description**, **Default Reminder Days** నింపండి.
3. **Fields on the certificate form** కింద, ఫారంకు అవసరమైన ప్రతి ఫీల్డ్‌కు **Show** ఆన్ చేయండి, తప్పనిసరిగా నింపాల్సినవాటికి **Required** ఆన్ చేయండి.
4. **Status** ను Active‌గానే ఉంచి **Save Document Type** నొక్కండి.
5. లిస్ట్‌లో మార్చడానికి పెన్సిల్, ఆపడానికి లేదా ఆన్ చేయడానికి స్విచ్, తొలగించడానికి డస్ట్‌బిన్ వాడండి.
6. **Specialties** ట్యాబ్‌లో ఒక **New specialty** టైప్ చేసి **Add** నొక్కండి. పేరు మార్చడానికి పెన్సిల్, ఆపడానికి స్విచ్ వాడండి.

> Careful: సర్టిఫికెట్లలో ఇప్పటికే వాడిన రకాన్ని తొలగించలేరు. బదులుగా దాన్ని ఆపివేయండి.

## సాధారణ సమస్యలు

- **Required ఆన్ కావడం లేదు.** ముందుగా **Show** ఆన్ చేయండి.
- **Region లేదా HQ ఆన్ చేస్తే State కూడా ఆన్ అయింది.** Region ఒక State లోపల, HQ ఒక Region లోపల ఎంచుకుంటారు, అందుకే పై స్థాయి అవసరం.
:::

::: section configuration
title: ఆమోదించేవారు, దశలు, రిమైండర్లు ఎంచుకోవడం
routes: /Compliance/Configuration
for: 
roles: 
designations: 
screenshot: configuration.png
hotspots: 1 @ 2.6,12.7,94.8,49.3 | 2 @ 4.6,36.9,90.8,14.5 | 3 @ 2.7,53.6,94.6,8.3 | 4 @ 2.6,64.3,94.8,35.7 | 5 @ 2.6,64.3,94.8,35.7
screenshot-phone: configuration.phone.jpg
hotspots-phone: 1 @ 3.1,6.8,93.8,54.9 | 2 @ 6.9,46.3,86.2,9.6 | 3 @ 3.3,56.8,93.3,4.8 | 4 @ 3.1,62.6,93.8,37.4 | 5 @ 3.1,62.6,93.8,37.4
tour: 1 > [data-help=cmp-cfg-settings] | 2 > [data-help=cmp-cfg-states] | 3 > [data-help=cmp-cfg-save] | 4 > [data-help=cmp-cfg-grid] | 5 > [data-help=cmp-cfg-grid]
minutes: 3
source-hash: e2b7061ca3b260fd
confidence: ok

**ఈ స్క్రీన్ దేనికి**
అడ్మినిస్ట్రేటర్లు **Certificate Configuration** ద్వారా ఎవరు ఆమోదిస్తారు, ప్రతి డాక్యుమెంట్ రకానికి ఏ ఆమోదాలు, రిమైండర్ రోజులు అవసరమో ఎంచుకుంటారు.

1. **Approval & notification settings** కింద **State approver**, **Central approver**, **Government approver**, **Compliance watcher** డెసిగ్నేషన్లు ఎంచుకోండి. ఒకే డెసిగ్నేషన్‌కు ఒకటి కంటే ఎక్కువ దశలు ఉండవచ్చు.
2. ఐచ్ఛికం: **Limit State approver to states** కింద State ఆమోదించేవారు చూసే రాష్ట్రాలను నొక్కండి. ఏదీ ఎంచుకోకపోతే అన్ని రాష్ట్రాలు.
3. **Save Settings** నొక్కండి. **Discard** మీ మార్పులను రద్దు చేస్తుంది.
4. **Approvals and reminders by document type**‌లో ఒక రకం పెన్సిల్ నొక్కండి. దానికి అవసరమైన ఆమోదాలకు **State**, **Central**, **Government** టిక్ చేసి, **Reminder Days** సెట్ చేయండి.
5. వరుస సేవ్ చేయడానికి టిక్ గుర్తు నొక్కండి. ఒక రకాన్ని యాక్టివ్ లేదా ఇనాక్టివ్ చేయడానికి స్విచ్ వాడండి.

> Tip: మార్పులు ఇకపై సబ్మిట్ చేసే సర్టిఫికెట్లకు మాత్రమే వర్తిస్తాయి. ఇప్పటికే ఆమోదంలో ఉన్న సర్టిఫికెట్లు తమ పాత మార్గంలోనే వెళ్తాయి.

## సాధారణ సమస్యలు

- **ఒక దశకు ఆమోదించేవారు లేనందున Submit తిరస్కరిస్తోంది.** ఆ దశకు ఒక డెసిగ్నేషన్ ఎంచుకుని సేవ్ చేయండి.
- **ఏ బాక్స్ టిక్ చేయని రకం ఏమవుతుంది?** దాని సర్టిఫికెట్లకు సబ్మిట్ చేసిన వెంటనే ఆమోదం వస్తుంది.
:::
