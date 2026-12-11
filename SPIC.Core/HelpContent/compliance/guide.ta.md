---
module: compliance
title: Compliance (உரிமங்கள் மற்றும் சான்றிதழ்கள்)
icon: bi-shield-check
order: 70
language: ta
category: நிர்வாகம்
note: புதிய மாட்யூல்: உரிமங்கள், சான்றிதழ்கள், ஒப்புதல்கள், புதுப்பித்தல் மற்றும் காலாவதி நினைவூட்டல்களைக் கண்காணிக்கலாம்
meta-source-hash: ddb6ac0d63542c69
---

::: section overview
title: இந்த மாட்யூல் உங்களுக்கு என்ன செய்யும்
routes: 
for: 
roles: 
designations: 
kind: overview
source-hash: 98479005282cdeb8
confidence: ok

ஒவ்வொரு உரிமத்தையும் சான்றிதழையும் (உதாரணமாக AV Van License அல்லது ஒரு இன்சூரன்ஸ் சான்றிதழ்) ஒரே இடத்தில் வைத்திருங்கள். தேதிகள் மற்றும் கோப்புடன் சேர்த்து, ஒப்புதல் வாங்கி, காலாவதி ஆகும் முன் புதுப்பியுங்கள். காலாவதி தேதி நெருங்கும்போது ஆப் உங்களுக்கு நினைவூட்டும்.

- record | icon: bi-file-earmark-plus | color: #0b6b3a
  title: சான்றிதழைச் சேர்க்கவும்
  text: ஆவண வகையைத் தேர்ந்தெடுத்து, தேதிகளை நிரப்பி, கோப்பை அப்லோட் செய்யுங்கள்.
- approve | icon: bi-shield-check | color: #d97706
  title: மூன்று வரை ஒப்புதல்கள்
  text: State, Central, Government ஒப்புதல் தருபவர்கள் சரிபார்ப்பார்கள். அந்த வகைக்குத் தேவையான கட்டங்கள் மட்டும்.
- renew | icon: bi-arrow-repeat | color: #2563eb
  title: நினைவூட்டலும் புதுப்பித்தலும்
  text: காலாவதிக்கு முன் நினைவூட்டல் வரும். புதுப்பித்தால், புதிய பதிப்பும் அதே ஒப்புதல்களைக் கடக்கும்.
:::

::: section flow
title: ஒரு சான்றிதழ் எப்படி நகர்கிறது, யார் செயல்படுவார்கள்
routes: 
for: 
roles: 
designations: 
kind: flow
source-hash: bf8bfbaacc21b6b0
confidence: ok

ஒவ்வொரு வரிசையும் ஒரு நபர், ஒவ்வொரு கட்டமும் ஒரு படி. ஒரு ஆவண வகைக்கு ஏதாவது கட்டம் தேவையில்லை என்றால், சான்றிதழ் நேராக அடுத்த கட்டத்துக்குப் போகும். ஒரு படியில் என்ன நடக்கிறது என்று பார்க்க அதைத் தட்டுங்கள்.

- creator | type: lane | color: #0b6b3a
  title: உருவாக்குபவர்
  sub: சான்றிதழ்களைச் சேர்த்துப் புதுப்பிப்பவர்
- state | type: lane | color: #0d9488
  title: State ஒப்புதல் தருபவர்
  sub: முதல் சரிபார்ப்பு
- central | type: lane | color: #2563eb
  title: Central ஒப்புதல் தருபவர்
  sub: தலைமை அலுவலகம்
- government | type: lane | color: #7c3aed
  title: Government ஒப்புதல் தருபவர்
  sub: கடைசி கட்டம்
- create | lane: creator | col: 1 | icon: bi-pencil-square | color: #64748b | next: state-check | screen: add-certificate
  title: சேர்த்துச் சமர்ப்பித்தல்
  status: Draft
  text: படிவத்தை நிரப்பி **Submit Document** அழுத்துங்கள். **Save as draft** அழுத்தினால் அது உங்களுக்கு மட்டும் சேமிக்கப்படும்.
- state-check | lane: state | col: 2 | icon: bi-geo-alt | color: #d97706 | next: central-check | return: create | screen: review-approve
  title: State ஒப்புதல்
  status: Pending State
  text: State ஒப்புதல் தருபவர் விவரங்களையும் கோப்பையும் சரிபார்த்து, கருத்து எழுதி, ஒப்புதல் தருவார் அல்லது நிராகரிப்பார்.
- central-check | lane: central | col: 3 | icon: bi-building | color: #d97706 | next: government-check | return: create | screen: review-approve
  title: Central ஒப்புதல்
  status: Pending Central
  text: அடுத்து தலைமை அலுவலகத்தில் Central ஒப்புதல் தருபவர் சரிபார்ப்பார்.
- government-check | lane: government | col: 4 | icon: bi-bank | color: #d97706 | next: approved | return: create | screen: review-approve
  title: Government ஒப்புதல்
  status: Pending Government
  text: Government ஒப்புதல் தருபவர் **CHECK LIST** மற்றும் **FEE RECEIPT** எண்ணையும் நிரப்புவார்.
- approved | lane: creator | col: 5 | icon: bi-patch-check | color: #16a34a | next: renew | screen: certificate-details
  title: ஒப்புதல் கிடைத்தது
  status: Approved
  text: கடைசியாகத் தேவைப்படும் ஒப்புதல் தருபவர் **Approve & Complete** அழுத்துவார். இனி காலாவதி தேதி வரை சான்றிதழ் செல்லுபடியாகும்.
- renew | lane: creator | col: 6 | icon: bi-arrow-repeat | color: #2563eb | screen: renew-certificate
  title: நினைவூட்டல் மற்றும் புதுப்பித்தல்
  status: Expiring soon
  text: காலாவதி தேதி நெருங்கும்போது நினைவூட்டல் வரும். **Renew** அழுத்தி, புதிய தேதிகளையும் கோப்பையும் சேர்த்துச் சமர்ப்பியுங்கள். புதிய பதிப்பும் அதே ஒப்புதல்களைக் கடக்கும்.
- rejected | lane: creator | col: 3 | icon: bi-x-octagon | color: #dc2626 | kind: exception | from: state-check | to: create | screen: resubmit-rejected
  title: நிராகரிக்கப்பட்டுத் திருப்பி அனுப்பப்பட்டது
  status: Rejected
  text: எந்த ஒப்புதல் தருபவரும் காரணம் சொல்லி நிராகரிக்கலாம். அது உருவாக்கியவருக்குத் திரும்பி வரும். அவர் சரிசெய்து **Resubmit Document** அழுத்துவார். ஒப்புதல் மீண்டும் முதல் கட்டத்திலிருந்து தொடங்கும்.
:::

::: section statuses
title: நீங்கள் பார்க்கும் எல்லா நிலைகளும்
routes: 
for: 
roles: 
designations: 
kind: statuses
source-hash: 39554ce09d1e3496
confidence: ok

- draft | color: #64748b
  label: Draft
  text: சேமிக்கப்பட்டது, ஆனால் அனுப்பப்படவில்லை. உருவாக்கியவர் மட்டுமே பார்க்கவும் மாற்றவும் முடியும்.
- pending-state | color: #d97706
  label: Pending State
  text: State ஒப்புதல் தருபவருக்காகக் காத்திருக்கிறது.
- pending-central | color: #d97706
  label: Pending Central
  text: Central ஒப்புதல் தருபவருக்காகக் காத்திருக்கிறது.
- pending-government | color: #d97706
  label: Pending Government
  text: Government ஒப்புதல் தருபவருக்காகக் காத்திருக்கிறது.
- approved | color: #16a34a
  label: Approved
  text: தேவையான எல்லா ஒப்புதல்களும் முடிந்தன.
- rejected | color: #dc2626
  label: Rejected
  text: காரணத்துடன் உருவாக்கியவருக்குத் திருப்பி அனுப்பப்பட்டது. சரிசெய்து மீண்டும் சமர்ப்பியுங்கள்.
- valid | color: #16a34a
  label: Valid
  text: ஒப்புதல் கிடைத்தது, காலாவதி தேதி இன்னும் தூரத்தில் உள்ளது.
- expiring | color: #f59e0b
  label: Expiring soon
  text: காலாவதி தேதி நினைவூட்டல் நாட்களுக்குள் வந்துவிட்டது. இப்போதே புதுப்பித்தலைத் தொடங்குங்கள்.
- expired | color: #b91c1c
  label: Expired
  text: காலாவதி தேதி கடந்துவிட்டது. சீக்கிரம் புதுப்பியுங்கள்.
- superseded | color: #475569
  label: Superseded
  text: பழைய பதிப்பு. ஒப்புதல் பெற்ற புதிய பதிப்பு இதன் இடத்தைப் பிடித்துவிட்டது.
:::

::: section roles
title: யார் என்ன செய்வார்கள்
routes: 
for: 
roles: 
designations: 
kind: roles
source-hash: e2d9062904850220
confidence: ok

உங்கள் அட்டை ஹைலைட் செய்யப்பட்டிருக்கும். உங்கள் பதவிக்கு (designation) அனுமதி உள்ள திரைகள் மட்டுமே உங்களுக்குத் தெரியும்.

- creator | color: #0b6b3a
  title: சான்றிதழ் உருவாக்குபவர்
  - சான்றிதழ்களைச் சேர்த்துக் கோப்புகளை அப்லோட் செய்வது
  - நிராகரிக்கப்பட்ட சான்றிதழ்களைச் சரிசெய்து மீண்டும் சமர்ப்பிப்பது
  - காலாவதி ஆகும் முன் சான்றிதழ்களைப் புதுப்பிப்பது
- approvers | color: #d97706
  title: State, Central, Government ஒப்புதல் தருபவர்கள்
  - உங்கள் கட்டத்தில் காத்திருக்கும் சான்றிதழ்களைச் சரிபார்ப்பது
  - ஒப்புதல் தருவது, அல்லது காரணத்துடன் நிராகரிப்பது
  - உங்கள் கட்டத்தில் இருக்கும்போது கோப்புகளைச் சேர்ப்பது அல்லது நீக்குவது
- watcher | color: #2563eb
  title: Compliance watcher (மேலாண்மை)
  - எல்லா மாநிலங்களின் எல்லாச் சான்றிதழ்களையும் பார்ப்பது
  - டாஷ்போர்டு மற்றும் ரிப்போர்ட்டுகளைப் படிப்பது
  - எல்லா அறிவிப்புகளையும் பெறுவது
- admin | color: #374151 | roles: Admin, SuperAdmin
  title: Compliance நிர்வாகி
  - ஆவண வகைகளை உருவாக்கி அவற்றின் புலங்களைத் தேர்ந்தெடுப்பது
  - ஒப்புதல் தரும் பதவிகளையும் கட்டங்களையும் தேர்ந்தெடுப்பது
  - நினைவூட்டல் நாட்களை அமைப்பது
:::

::: section faq
title: பிரச்சினைகளும் தீர்வுகளும்
routes: 
for: 
roles: 
designations: 
kind: faq
source-hash: a84d00719485615d
confidence: ok

- rejected-what-now | popular: true
  q: என் சான்றிதழ் நிராகரிக்கப்பட்டது. இப்போது என்ன செய்வது?
  a: அதைத் திறந்து சிவப்புப் பெட்டியில் உள்ள காரணத்தைப் படியுங்கள். **Edit & Resubmit** அழுத்தி, சரிசெய்து, **Resubmit Document** அழுத்துங்கள். ஒப்புதல் மீண்டும் முதல் கட்டத்திலிருந்து தொடங்கும்.
- renew-missing | popular: true
  q: என் சான்றிதழில் Renew தெரியவில்லை
  a: **Renew** தற்போதைய, **Approved** பதிப்பில் மட்டுமே தெரியும், அதுவும் வேறு புதுப்பித்தல் திறந்திருக்காதபோது மட்டும். சான்றிதழ்களில் உங்களுக்கு Entry உரிமையும் வேண்டும்.
- not-approver
  q: Approvals பக்கம் "You are not an approver" என்று காட்டுகிறது
  a: **Certificate Configuration** பக்கத்தில் உங்கள் பதவி ஒப்புதல் தருபவராகத் தேர்ந்தெடுக்கப்படவில்லை. உங்கள் நிர்வாகியிடம் கேளுங்கள்.
- submit-refused
  q: Submit Document ஒரு செய்தியைக் காட்டுகிறது, அனுப்பவில்லை
  a: கட்டாயப் புலம் காலியாக இருக்கலாம், கோப்பு பெரிதாக இருக்கலாம், அல்லது தேவையான ஒப்புதல் கட்டத்துக்கு இன்னும் ஒப்புதல் தருபவர் இல்லாமல் இருக்கலாம். செய்தியைப் படித்துச் சரிசெய்து மீண்டும் **Submit Document** அழுத்துங்கள்.
- old-version
  q: பட்டியலில் ஏன் பழைய பதிப்பு தெரிகிறது?
  a: **Current only** டிக் செய்திருக்கும்போது மட்டுமே தற்போதைய பதிப்புகள் மட்டும் தெரியும். பழைய பதிப்புகளையும் பார்க்க அதன் டிக்கை எடுங்கள்.
:::

::: section dashboard
title: Compliance Dashboard-ஐப் படிப்பது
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

**இந்தத் திரை எதற்கு**
**Compliance Dashboard** எத்தனை சான்றிதழ்கள் செல்லுபடியாகின்றன, காலாவதி ஆகப்போகின்றன, காத்திருக்கின்றன, எதற்கு நீங்கள் செயல்பட வேண்டும் என்று காட்டும். இதில் மூன்று காட்சிகள் உள்ளன: உருவாக்குபவர்களுக்கு **My documents**, ஒப்புதல் தருபவர்களுக்கு **Approvals**, watcher மற்றும் நிர்வாகிகளுக்கு **Management**.

1. ஒன்றுக்கு மேற்பட்ட காட்சிகள் தெரிந்தால், மேலே **My documents**, **Approvals** அல்லது **Management** தேர்ந்தெடுங்கள்.
2. எண்ணிக்கைகளைக் குறைக்க ஒரு **State** அல்லது **Document type** தேர்ந்தெடுங்கள். **Approvals** காட்சியில் **Validity** தெரியாது. எல்லாவற்றையும் மீண்டும் பார்க்க **Clear filters** அழுத்துங்கள்.
3. **Valid**, **Expiring soon**, **Expired**, **Pending approval** போன்ற அட்டைகளைப் படியுங்கள். ஒரு அட்டையைத் தட்டினால் அதற்கான பட்டியல் திறக்கும்.
4. **Certificate Health** செல்லுபடியாகும் சான்றிதழ்களின் பங்கைக் காட்டும். **Validity Trend** அடுத்த 6 மாதங்களில் ஒவ்வொரு மாதமும் எத்தனை காலாவதி ஆகும் என்று காட்டும்.
5. கீழே **Needs my attention** (அல்லது **Certificates requiring attention**) காலாவதியான, காலாவதி ஆகப்போகும், திருப்பி அனுப்பப்பட்ட சான்றிதழ்களைப் பட்டியலிடும். **Approvals** காட்சியில் **Waiting for my approval** உங்கள் வரிசையை **Review** பட்டனுடன் காட்டும்.

> Tip: **Management** காட்சியில் **Approval pipeline** மற்றும் **State-wise status** அட்டவணையும் தெரியும்.

## பொதுவான பிரச்சினைகள்

- **டாஷ்போர்டில் ஒரே ஒரு காட்சி மட்டும் தெரிகிறது.** உங்கள் பதவிக்கு அனுமதி உள்ள காட்சிகள் மட்டுமே தெரியும்.
- **எல்லா எண்களும் பூஜ்ஜியமாக உள்ளன.** உங்கள் ஃபில்டர்கள் மிகக் குறுகலாக இருக்கலாம். **Clear filters** அழுத்துங்கள்.
:::

::: section add-certificate
title: புதிய சான்றிதழைச் சேர்ப்பது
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

**இந்தத் திரை எதற்கு**
**Certificates** பக்கத்தில் உள்ள **Add New Document / Request** படிவத்தில் ஒரு உரிமம் அல்லது சான்றிதழைப் பதிவு செய்து ஒப்புதலுக்கு அனுப்பலாம்.

1. **Document / Application Type**-ல் வகையைத் தேர்ந்தெடுங்கள். படிவம் மாறி, இந்த வகைக்குத் தேவையான புலங்களை மட்டும் காட்டும். கட்டாயப் புலத்தில் சிவப்பு நட்சத்திரம் இருக்கும்.
2. புலங்களை நிரப்புங்கள், உதாரணமாக **State**, **Region**, **HQ**, **Entity (dealer)**, **Specialty**, **Date of Issue**, **Date of Expiry**, **Reminder Days**. முதலில் State, பிறகு Region, பிறகு HQ தேர்ந்தெடுங்கள்.
3. **Upload Doc**-ன் கீழ் **Upload A File** தட்டுங்கள் அல்லது கோப்பைப் பெட்டிக்குள் இழுத்து விடுங்கள். தேவைப்பட்டால் **Remarks / Notes** சேர்க்கவும்.
4. ஒப்புதலுக்கு அனுப்ப **Submit Document** அழுத்துங்கள், பிறகு முடிக்க **Save as draft** அழுத்துங்கள். **Clear Form** படிவத்தைக் காலி செய்யும்.
5. உங்கள் புதிய பதிவு வலது பக்கம் **Submitted Records & Status**-ன் கீழ் தெரியும். அதைத் தொடர்ந்து பார்க்க **Details** தட்டுங்கள்.

> Tip: அந்த வகைக்கு ஒப்புதல் தேவையில்லை என்றால், சமர்ப்பித்தவுடனே சான்றிதழுக்கு ஒப்புதல் கிடைத்துவிடும்.

## புலங்களின் விளக்கம்

| புலம் | என்ன நிரப்ப வேண்டும் |
|---|---|
| **Document / Application Type** | சான்றிதழின் வகை. கட்டாயம். |
| **Entity (dealer)** | டீலரின் பெயர் அல்லது கோடைத் தட்டச்சு செய்து பட்டியலில் இருந்து தேர்ந்தெடுங்கள். |
| **Date of Expiry** | செல்லுபடியாகும் கடைசி நாள். நினைவூட்டல்கள் இந்தத் தேதியிலிருந்து பின்னோக்கிக் கணக்கிடப்படும். |
| **Reminder Days** | காலாவதிக்கு எத்தனை நாள் முன் நினைவூட்டல் தொடங்க வேண்டும். |
| **Upload Doc** | PDF, JPG, PNG, WEBP, DOC அல்லது DOCX, ஒவ்வொன்றும் 10 MB வரை. |

## பொதுவான பிரச்சினைகள்

- **எனக்குப் படிவம் தெரியவில்லை.** சேர்ப்பதற்குச் சான்றிதழ்களில் Entry உரிமை வேண்டும். உங்கள் நிர்வாகியிடம் கேளுங்கள்.
- **கோப்பு ஏற்கப்படவில்லை.** பட்டியலில் உள்ள கோப்பு வகைகளில் ஒன்றை, 10 MB வரை, பயன்படுத்துங்கள்.
- **அப்லோட் அல்லது சமர்ப்பிப்பு தோல்வியடைந்தது.** உங்கள் வேலை டிராஃப்டாகச் சேமிக்கப்பட்டிருக்கும். மீண்டும் **Submit Document** அழுத்துங்கள்.
:::

::: section certificate-list
title: சான்றிதழ்களைக் கண்டுபிடித்து நிர்வகிப்பது
routes: /Compliance/Certificates
for: 
roles: 
designations: 
screenshot: certificate-list.png
screenshot-phone: certificate-list.phone.jpg
minutes: 2
source-hash: 568b8338a58219ee
confidence: ok

**இந்தத் திரை எதற்கு**
படிவத்துக்குக் கீழே, **Certificates** பக்கம் நீங்கள் பார்க்கக்கூடிய எல்லாச் சான்றிதழ்களையும் அவற்றின் தேதிகள், கோப்பு, நிலையுடன் பட்டியலிடும்.

1. ஃபில்டர்களைப் பயன்படுத்துங்கள்: **Document type**, **State**, **Status**, **Validity**.
2. **Current only** பழைய பதிப்புகளை மறைக்கும். **Mine** நீங்கள் சேர்த்த சான்றிதழ்களை மட்டும் காட்டும்.
3. **Status** நெடுவரிசையில் ஒப்புதல் நிலையைப் பாருங்கள். ஒப்புதல் பெற்றவற்றுக்கு **Valid**, **Expiring soon** அல்லது **Expired** என்றும் தெரியும்.
4. கோப்பைத் திறக்க **Uploaded Doc**-ல் உள்ள கோப்புப் பெயரைத் தட்டுங்கள்.
5. விவரங்களைத் திறக்க **View** அழுத்துங்கள். **Draft** அல்லது **Rejected** சான்றிதழை மாற்ற **Edit** அழுத்துங்கள்.
6. மேலும் வசதிகளுக்கு மூன்று புள்ளிகளைத் தட்டுங்கள்: **Renew**, **History**, **Delete draft**.

> Careful: **Delete draft** டிராஃப்டையும் அதன் கோப்புகளையும் நீக்கிவிடும். அதைத் திரும்பப் பெற முடியாது.

## பொதுவான பிரச்சினைகள்

- **"No certificates match these filters" என்று வருகிறது.** **Clear filters** அழுத்துங்கள்.
- **Edit பட்டன் இல்லை என்கிறது.** **Draft** அல்லது **Rejected** சான்றிதழை உருவாக்கியவர் மட்டுமே மாற்ற முடியும். மற்றவர்கள் பார்க்க மட்டுமே முடியும்.
:::

::: section certificate-details
title: ஒரு சான்றிதழின் விவரங்களைப் பார்ப்பது
routes: /Compliance/Certificates/{id}
for: 
roles: 
designations: 
screenshot: certificate-details.png
screenshot-phone: certificate-details.phone.jpg
minutes: 2
source-hash: 941cdf1fa985d8d6
confidence: ok

**இந்தத் திரை எதற்கு**
**Certificate Details** திரை ஒரு சான்றிதழைப் பற்றிய எல்லாவற்றையும் காட்டும்: அதன் நிலை, ஒப்புதல்களில் அது எங்கே இருக்கிறது, அதன் கோப்புகள், முந்தைய எல்லாப் பதிப்புகளும்.

1. பட்டியலில் **View** மூலம் அல்லது பதிவு அட்டையில் **Details** மூலம் ஒரு சான்றிதழைத் திறங்கள்.
2. மேலே நிலை, செல்லுபடி, இன்னும் எத்தனை நாள் உள்ளது (அல்லது எத்தனை நாள் தாமதம்) என்று பாருங்கள்.
3. **Approval progress** அந்த வகைக்குத் தேவையான ஒவ்வொரு கட்டத்தையும், எவை முடிந்தன என்றும் காட்டும்.
4. **Details** தேதிகளையும் இடத்தையும் காட்டும். **Files** அப்லோட் செய்த கோப்புகளைப் பட்டியலிடும்: திறக்க ஒன்றைத் தட்டுங்கள்.
5. **Approver comments** ஒவ்வொரு ஒப்புதல் தருபவரும் எழுதியதைக் காட்டும். Government கட்டத்தில் **Check list** மற்றும் **Fee receipt no**-வும் தெரியும்.
6. **Version history** எல்லாப் பதிப்புகளையும் (முதல் வெளியீடு மற்றும் புதுப்பித்தல்கள்) பட்டியலிடும். **Activity** ஒவ்வொரு படியையும் நேரம் மற்றும் நபருடன் பட்டியலிடும்.
7. கீழே உள்ள பட்டன்கள் தெரிந்தால் பயன்படுத்துங்கள்: **Edit draft**, **Edit & Resubmit**, **Renew**, **Delete draft**, அல்லது ஒப்புதல் தருபவருக்கு **Review**.

## பொதுவான பிரச்சினைகள்

- **எனக்கு "Earlier version" என்று தெரிகிறது.** இந்தப் பதிப்புக்குப் பதில் புதியது வந்துவிட்டது. **Go to the current version** தட்டுங்கள்.
- **"Could not load this certificate" என்று வருகிறது.** உங்கள் மாநிலம் அல்லது பதவிக்கு அது தெரியாமல் இருக்கலாம்.
:::

::: section resubmit-rejected
title: நிராகரிக்கப்பட்ட சான்றிதழைச் சரிசெய்து மீண்டும் சமர்ப்பிப்பது
routes: /Compliance/Certificates, /Compliance/Certificates/{id}
for: 
roles: 
designations: 
minutes: 2
source-hash: adf7ef63fee128e4
confidence: ok

**இந்தத் திரை எதற்கு**
ஒப்புதல் தருபவர் உங்கள் சான்றிதழை நிராகரித்தால், அது காரணத்துடனும் ஒரு அறிவிப்புடனும் உங்களிடம் திரும்பி வரும். அதைச் சரிசெய்து மீண்டும் அனுப்புங்கள்.

1. அறிவிப்பைத் திறங்கள், அல்லது **Rejected** நிலையுள்ள சான்றிதழைக் கண்டுபிடியுங்கள்.
2. சிவப்பு **Rejected at** பெட்டியைப் படியுங்கள். அது கட்டத்தையும் காரணத்தையும் காட்டும்.
3. **Edit & Resubmit** (விவரப் பக்கத்தில்) அல்லது **Edit** (பட்டியலில்) அழுத்துங்கள். உங்கள் தகவலுடன் படிவம் திறக்கும்.
4. புலங்களைச் சரிசெய்யுங்கள். தவறான கோப்பைக் குப்பைத்தொட்டி ஐகானால் நீக்கி, சரியானதை அப்லோட் செய்யுங்கள்.
5. **Resubmit Document** அழுத்துங்கள். ஒப்புதல் மீண்டும் முதல் கட்டத்திலிருந்து தொடங்கும்.

## பொதுவான பிரச்சினைகள்

- **என்னால் சான்றிதழை மாற்ற முடியவில்லை.** நிராகரிக்கப்பட்ட சான்றிதழை உருவாக்கியவர் மட்டுமே மாற்ற முடியும்.
:::

::: section renew-certificate
title: காலாவதி ஆகும் முன் சான்றிதழைப் புதுப்பிப்பது
routes: /Compliance/Certificates, /Compliance/Certificates/{id}
for: ComplianceCertificates.Entry
roles: 
designations: 
minutes: 2
source-hash: ab8cb9581d517e29
confidence: ok

**இந்தத் திரை எதற்கு**
புதுப்பித்தால், ஒப்புதல் பெற்ற சான்றிதழுக்கு ஒரு புதிய பதிப்பு உருவாகும். புதுப்பித்தலுக்கு முழு ஒப்புதல் கிடைக்கும் வரை பழைய பதிப்பே செல்லுபடியாகும்.

1. சான்றிதழைக் கண்டுபிடியுங்கள். **Expiring soon** மற்றும் **Expired** சான்றிதழ்கள் டாஷ்போர்டிலும் தெரியும்.
2. விவரப் பக்கத்தில் **Renew** அழுத்துங்கள், அல்லது பட்டியலில் மூன்று புள்ளிகளைத் தட்டி **Renew** தேர்ந்தெடுங்கள்.
3. வகை, இடம், entity, specialty ஏற்கனவே நிரப்பப்பட்டு படிவம் திறக்கும். ஒரு மஞ்சள் பெட்டி **Renewal of** மற்றும் முந்தைய காலாவதி தேதியைக் காட்டும்.
4. புதிய **Date of Issue** மற்றும் **Date of Expiry** நிரப்பி, புதிய சான்றிதழ் கோப்பை அப்லோட் செய்யுங்கள்.
5. **Submit Document** அழுத்துங்கள். புதுப்பித்தலும் முன்பு போலவே அதே ஒப்புதல்களைக் கடக்கும்.

> Tip: புதுப்பித்தலுக்கு ஒப்புதல் கிடைத்ததும், அதுவே தற்போதைய பதிப்பாகும், பழையது **Superseded** என்று தெரியும்.

## பொதுவான பிரச்சினைகள்

- **Renew பட்டன் காணவில்லை.** ஏற்கனவே ஒரு புதுப்பித்தல் திறந்திருக்கலாம், அல்லது இது தற்போதைய ஒப்புதல் பெற்ற பதிப்பு இல்லாமல் இருக்கலாம்.
- **தவறுதலாகப் புதுப்பித்தலைத் தொடங்கிவிட்டேன்.** அதைத் திறந்து **Delete draft** பயன்படுத்துங்கள்.
:::

::: section approvals-list
title: என் ஒப்புதலுக்காகக் காத்திருக்கும் சான்றிதழ்களைப் பார்ப்பது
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

**இந்தத் திரை எதற்கு**
**Approvals** பக்கம் உங்கள் கட்டத்தில் காத்திருக்கும் சான்றிதழ்களையும், நீங்கள் ஒப்புதல் தந்த அல்லது நிராகரித்தவற்றையும் பட்டியலிடும்.

1. உங்கள் கட்ட டேபைத் தேர்ந்தெடுங்கள்: **State**, **Central** அல்லது **Government**. உங்கள் பதவி ஒப்புதல் தரும் கட்டங்கள் மட்டுமே தெரியும். எண் எத்தனை காத்திருக்கின்றன என்று காட்டும்.
2. **Pending**, **Approved by me** அல்லது **Rejected by me** தேர்ந்தெடுங்கள்.
3. பட்டியலைச் சரிபாருங்கள்: **Submitted On**, **Age** (காத்திருக்கும் நாட்கள்), **Created By**, அது **New**-ஆ அல்லது புதுப்பித்தலா என்று.
4. காத்திருக்கும் சான்றிதழைத் திறக்க **Review** அழுத்துங்கள். மற்ற பட்டியல்களில் பார்க்க **View** அழுத்துங்கள்.

## பொதுவான பிரச்சினைகள்

- **"You are not an approver" என்று வருகிறது.** உங்கள் பதவி எந்தக் கட்டத்துக்கும் தேர்ந்தெடுக்கப்படவில்லை. உங்கள் நிர்வாகியிடம் கேளுங்கள்.
- **பட்டியல் காலியாக உள்ளது.** இப்போது உங்கள் கட்டத்தில் எதுவும் காத்திருக்கவில்லை.
:::

::: section review-approve
title: ஒரு சான்றிதழைச் சரிபார்த்து ஒப்புதல் தருவது
routes: /Compliance/Approvals/{id}
for: 
roles: 
designations: 
screenshot: review-approve.png
screenshot-phone: review-approve.phone.jpg
minutes: 3
source-hash: 5da56afd65ae8a55
confidence: ok

**இந்தத் திரை எதற்கு**
சரிபார்ப்புத் திரை (**State Approval**, **Central Approval** அல்லது **Government Approval**) சமர்ப்பித்த விவரங்களைப் படிக்க மட்டும் காட்டும். நீங்கள் கருத்து எழுதி ஒப்புதல் தருவீர்கள் அல்லது நிராகரிப்பீர்கள்.

1. பட்டியல், டாஷ்போர்டு அல்லது ஒரு அறிவிப்பில் இருந்து **Review** மூலம் சான்றிதழைத் திறங்கள்.
2. விவரங்களைச் சரிபார்த்து, கண் ஐகானால் ஒவ்வொரு கோப்பையும் திறந்து பாருங்கள். உங்கள் கட்டத்தில் இருக்கும்போது ஒரு கோப்பை நீக்கலாம் அல்லது வேறொன்றை அப்லோட் செய்யலாம்.
3. முந்தைய கட்டங்களின் கருத்துகளைப் படியுங்கள். உங்கள் கட்டத்தின் கருத்துப் பெட்டியில் உங்கள் கருத்தை எழுதுங்கள்.
4. **Government Approval** கட்டத்தில் **CHECK LIST** மற்றும் **FEE RECEIPT** எண்ணையும் நிரப்புங்கள்.
5. ஒப்புதல் தர **Approve** (இன்னும் கட்டங்கள் உள்ளன) அல்லது **Approve & Complete** (இதுவே கடைசி கட்டம்) அழுத்துங்கள்.
6. மறுக்க **Reject** அழுத்தி, **Reason** எழுதி, மீண்டும் **Reject** அழுத்துங்கள். அது உருவாக்கியவருக்குத் திரும்பிப் போகும்.

> Careful: நிராகரித்த பிறகு, உருவாக்கியவர் மீண்டும் சமர்ப்பிப்பார், தேவையான எல்லாக் கட்டங்களும் தொடக்கத்திலிருந்து மீண்டும் ஒப்புதல் தர வேண்டும்.

## பொதுவான பிரச்சினைகள்

- **"This certificate is not waiting for your approval" என்று வருகிறது.** அது அடுத்த கட்டத்துக்குப் போயிருக்கலாம் அல்லது நீங்கள் ஒப்புதல் தராத கட்டத்தில் இருக்கலாம். **Open its details** தட்டுங்கள்.
- **"Enter the reason for rejecting" என்று வருகிறது.** காரணம் கட்டாயம்.
:::

::: section reports
title: Compliance Reports-ஐப் பயன்படுத்துவது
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

**இந்தத் திரை எதற்கு**
**Compliance Reports** ஐந்து பட்டியல்களைத் தரும். அவற்றை ஃபில்டர் செய்து Excel-ஆகப் பதிவிறக்கலாம்.

1. ஒரு டேபைத் தேர்ந்தெடுங்கள்: **Certificate register**, **Expiry**, **Pending approvals**, **Approval turnaround** அல்லது **Renewal history**.
2. ஃபில்டர்களை அமையுங்கள்: **Document type**, **State**, **Created by**, **Date range on**, **From**, **To**. Register-ல் **Status**, **Validity**, **Include old versions**-ம் உண்டு. **Expiry**-ல் **Next 30 days**, **Next 60 days**, **Next 90 days** அல்லது **Already expired** தேர்ந்தெடுங்கள்.
3. வரிசை எண்ணிக்கையையும் **Valid**, **Expiring soon**, **Pending** போன்ற மொத்தங்களையும் படியுங்கள்.
4. வரிசைகளில் தேடி, பட்டியலைப் பதிவிறக்க **Excel** அழுத்துங்கள். **Copy**, **CSV**, **PDF**, **Print**-ம் வேலை செய்யும்.

> Tip: Register-ன் Excel கோப்பில் திரையில் இருப்பதை விட அதிக நெடுவரிசைகள் இருக்கும்.

## பொதுவான பிரச்சினைகள்

- **"Showing the first ... rows" என்று வருகிறது.** ரிப்போர்ட் மிகப் பெரியது. ஃபில்டர்களைக் குறுக்குங்கள்.
- **From மற்றும் To தேதிகள் ஏற்கப்படவில்லை.** From தேதி To தேதிக்கு முன் இருக்க வேண்டும்.
:::

::: section notifications
title: Compliance அறிவிப்புகளும் மணியும்
routes: /Compliance/Notifications
for: 
roles: 
designations: 
screenshot: notifications.png
screenshot-phone: notifications.phone.jpg
minutes: 1
source-hash: 70db8804e05b9e8d
confidence: ok

**இந்தத் திரை எதற்கு**
**Compliance Notifications** உங்கள் ஒப்புதல் கோரிக்கைகள், முடிவுகள், காலாவதி நினைவூட்டல்களைப் பட்டியலிடும். ஆப்பின் மேலே உள்ள மணி, படிக்காத Publicity மற்றும் Compliance அறிவிப்புகளைச் சேர்த்து எண்ணும்.

1. மணியைத் தட்டுங்கள். படிக்காத Publicity அறிவிப்புகள் இல்லை என்றால் அது **Compliance Notifications**-ஐத் திறக்கும்.
2. படிக்காத அறிவிப்புகள் ஒரு புள்ளியுடன் ஹைலைட் ஆகியிருக்கும். மற்றவற்றை மறைக்க **Unread only**-ஐ ஆன் செய்யுங்கள்.
3. ஒரு அறிவிப்பைத் தட்டுங்கள். ஒப்புதல் கோரிக்கை சரிபார்ப்புத் திரையைத் திறக்கும், மற்ற அறிவிப்புகள் சான்றிதழைத் திறக்கும்.
4. எண்ணிக்கையை அழிக்க **Mark all read** அழுத்துங்கள்.

## பொதுவான பிரச்சினைகள்

- **"No notifications yet" என்று வருகிறது.** உங்கள் சான்றிதழ்களில் இன்னும் எதுவும் நடக்கவில்லை.
- **மணி Publicity-ஐத் திறந்தது.** முதலில் Publicity அறிவிப்புகளைப் படியுங்கள், அல்லது Compliance மெனுவைத் திறந்து அறிவிப்புப் பக்கத்தைத் தேர்ந்தெடுங்கள்.
:::

::: section document-types
title: ஆவண வகைகளையும் specialty-களையும் அமைப்பது
routes: /Compliance/DocumentTypes
for: 
roles: 
designations: 
screenshot: document-types.png
screenshot-phone: document-types.phone.jpg
minutes: 3
source-hash: 2839cfd923f0448a
confidence: ok

**இந்தத் திரை எதற்கு**
நிர்வாகிகள் **Document Types** மூலம் ஒவ்வொரு வகைச் சான்றிதழையும் உருவாக்கி, அதன் படிவம் எந்தப் புலங்களைக் காட்ட வேண்டும் என்று தேர்ந்தெடுப்பார்கள். **Specialties** டேப் Specialty பட்டியலை வைத்திருக்கும்.

1. **Add Document Type** அழுத்துங்கள்.
2. **Name**, ஒரு **Description**, **Default Reminder Days** நிரப்புங்கள்.
3. **Fields on the certificate form**-ன் கீழ், படிவத்துக்குத் தேவையான ஒவ்வொரு புலத்துக்கும் **Show**-ஐ ஆன் செய்யுங்கள், கட்டாயம் நிரப்ப வேண்டியவற்றுக்கு **Required**-ஐ ஆன் செய்யுங்கள்.
4. **Status**-ஐ Active-ஆகவே விட்டு **Save Document Type** அழுத்துங்கள்.
5. பட்டியலில் மாற்ற பென்சிலையும், செயலிழக்க அல்லது செயல்படுத்த ஸ்விட்சையும், நீக்க குப்பைத்தொட்டியையும் பயன்படுத்துங்கள்.
6. **Specialties** டேபில் ஒரு **New specialty** தட்டச்சு செய்து **Add** அழுத்துங்கள். பெயர் மாற்ற பென்சிலையும், செயலிழக்க ஸ்விட்சையும் பயன்படுத்துங்கள்.

> Careful: சான்றிதழ்களில் ஏற்கனவே பயன்படுத்திய வகையை நீக்க முடியாது. அதற்குப் பதில் செயலிழக்கச் செய்யுங்கள்.

## பொதுவான பிரச்சினைகள்

- **Required-ஐ ஆன் செய்ய முடியவில்லை.** முதலில் **Show**-ஐ ஆன் செய்யுங்கள்.
- **Region அல்லது HQ ஆன் செய்ததும் State-ம் ஆன் ஆகிவிட்டது.** Region ஒரு State-க்குள்ளும், HQ ஒரு Region-க்குள்ளும் தேர்ந்தெடுக்கப்படுகிறது, அதனால் மேல் நிலை தேவை.
:::

::: section configuration
title: ஒப்புதல் தருபவர்கள், கட்டங்கள், நினைவூட்டல்களைத் தேர்ந்தெடுப்பது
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

**இந்தத் திரை எதற்கு**
நிர்வாகிகள் **Certificate Configuration** மூலம் யார் ஒப்புதல் தருவார்கள், ஒவ்வொரு ஆவண வகைக்கும் எந்த ஒப்புதல்கள் மற்றும் நினைவூட்டல் நாட்கள் தேவை என்று தேர்ந்தெடுப்பார்கள்.

1. **Approval & notification settings**-ன் கீழ் **State approver**, **Central approver**, **Government approver**, **Compliance watcher** பதவிகளைத் தேர்ந்தெடுங்கள். ஒரே பதவி ஒன்றுக்கு மேற்பட்ட கட்டங்களை வைத்திருக்கலாம்.
2. விருப்பப்பட்டால்: **Limit State approver to states**-ன் கீழ் State ஒப்புதல் தருபவர் கவனிக்கும் மாநிலங்களைத் தட்டுங்கள். எதுவும் தேர்ந்தெடுக்காவிட்டால் எல்லா மாநிலங்களும்.
3. **Save Settings** அழுத்துங்கள். **Discard** உங்கள் மாற்றங்களைத் திருப்பிவிடும்.
4. **Approvals and reminders by document type**-ல் ஒரு வகையின் பென்சிலை அழுத்துங்கள். அதற்குத் தேவையான ஒப்புதல்களுக்கு **State**, **Central**, **Government** டிக் செய்து, **Reminder Days** அமையுங்கள்.
5. வரிசையைச் சேமிக்க டிக் குறியை அழுத்துங்கள். ஒரு வகையைச் செயலில் அல்லது செயலற்றதாக்க ஸ்விட்சைப் பயன்படுத்துங்கள்.

> Tip: மாற்றங்கள் இனிமேல் சமர்ப்பிக்கப்படும் சான்றிதழ்களுக்கு மட்டுமே பொருந்தும். ஏற்கனவே ஒப்புதலில் உள்ள சான்றிதழ்கள் தங்கள் பாதையையே பின்பற்றும்.

## பொதுவான பிரச்சினைகள்

- **ஒரு கட்டத்துக்கு ஒப்புதல் தருபவர் இல்லாததால் Submit மறுக்கப்படுகிறது.** அந்தக் கட்டத்துக்கு ஒரு பதவியைத் தேர்ந்தெடுத்துச் சேமியுங்கள்.
- **எந்தப் பெட்டியும் டிக் செய்யாத வகை என்ன ஆகும்?** அதன் சான்றிதழ்களுக்குச் சமர்ப்பித்தவுடனே ஒப்புதல் கிடைத்துவிடும்.
:::
