---
module: compliance
title: Compliance (परवाने आणि प्रमाणपत्रे)
icon: bi-shield-check
order: 70
language: mr
category: प्रशासन
note: नवीन मॉड्यूल: परवाने, प्रमाणपत्रे, मंजुरी, नूतनीकरण आणि मुदत संपण्याचे रिमाइंडर ट्रॅक करा
meta-source-hash: ddb6ac0d63542c69
---

::: section overview
title: हे मॉड्यूल तुमच्यासाठी काय करते
routes: 
for: 
roles: 
designations: 
kind: overview
source-hash: 98479005282cdeb8
confidence: ok

प्रत्येक परवाना आणि प्रमाणपत्र (उदा. AV Van License किंवा विमा प्रमाणपत्र) एकाच ठिकाणी ठेवा. तारखा आणि फाईलसह ते जोडा, मंजुरी घ्या आणि मुदत संपण्यापूर्वी त्याचे नूतनीकरण करा. मुदतीची तारीख जवळ आली की ॲप तुम्हाला आठवण करून देते.

- record | icon: bi-file-earmark-plus | color: #0b6b3a
  title: प्रमाणपत्र जोडा
  text: डॉक्युमेंटचा प्रकार निवडा, तारखा भरा आणि फाईल अपलोड करा.
- approve | icon: bi-shield-check | color: #d97706
  title: तीनपर्यंत मंजुरी
  text: State, Central आणि Government मंजुरी देणारे ते तपासतात, फक्त त्या प्रकाराला लागणारे टप्पे.
- renew | icon: bi-arrow-repeat | color: #2563eb
  title: रिमाइंडर आणि नूतनीकरण
  text: मुदत संपण्यापूर्वी रिमाइंडर येतो. नूतनीकरण केल्यावर नवीन आवृत्तीही त्याच मंजुरींमधून जाते.
:::

::: section flow
title: प्रमाणपत्र कसे पुढे जाते आणि कोण काम करते
routes: 
for: 
roles: 
designations: 
kind: flow
source-hash: bf8bfbaacc21b6b0
confidence: ok

प्रत्येक ओळ एक व्यक्ती आहे आणि प्रत्येक बॉक्स एक टप्पा. एखाद्या डॉक्युमेंट प्रकाराला एखादा टप्पा लागत नसेल तर प्रमाणपत्र थेट पुढच्या टप्प्यावर जाते. एखाद्या टप्प्यावर काय होते ते पाहण्यासाठी त्यावर टॅप करा.

- creator | type: lane | color: #0b6b3a
  title: तयार करणारे
  sub: प्रमाणपत्रे जोडतात आणि नूतनीकरण करतात
- state | type: lane | color: #0d9488
  title: State मंजुरी देणारे
  sub: पहिली तपासणी
- central | type: lane | color: #2563eb
  title: Central मंजुरी देणारे
  sub: मुख्य कार्यालय
- government | type: lane | color: #7c3aed
  title: Government मंजुरी देणारे
  sub: शेवटचा टप्पा
- create | lane: creator | col: 1 | icon: bi-pencil-square | color: #64748b | next: state-check | screen: add-certificate
  title: जोडा आणि सबमिट करा
  status: Draft
  text: फॉर्म भरा आणि **Submit Document** दाबा. **Save as draft** दाबल्यास ते फक्त तुमच्यासाठी जतन होते.
- state-check | lane: state | col: 2 | icon: bi-geo-alt | color: #d97706 | next: central-check | return: create | screen: review-approve
  title: State मंजुरी
  status: Pending State
  text: State मंजुरी देणारे तपशील आणि फाईल तपासतात, टिप्पणी लिहितात आणि मंजूर किंवा नामंजूर करतात.
- central-check | lane: central | col: 3 | icon: bi-building | color: #d97706 | next: government-check | return: create | screen: review-approve
  title: Central मंजुरी
  status: Pending Central
  text: त्यानंतर मुख्य कार्यालयातील Central मंजुरी देणारे ते तपासतात.
- government-check | lane: government | col: 4 | icon: bi-bank | color: #d97706 | next: approved | return: create | screen: review-approve
  title: Government मंजुरी
  status: Pending Government
  text: Government मंजुरी देणारे **CHECK LIST** आणि **FEE RECEIPT** क्रमांकही भरतात.
- approved | lane: creator | col: 5 | icon: bi-patch-check | color: #16a34a | next: renew | screen: certificate-details
  title: मंजूर
  status: Approved
  text: शेवटचे आवश्यक मंजुरी देणारे **Approve & Complete** दाबतात. आता प्रमाणपत्र त्याच्या मुदतीच्या तारखेपर्यंत वैध आहे.
- renew | lane: creator | col: 6 | icon: bi-arrow-repeat | color: #2563eb | screen: renew-certificate
  title: रिमाइंडर आणि नूतनीकरण
  status: Expiring soon
  text: मुदतीची तारीख जवळ आल्यावर रिमाइंडर येतो. **Renew** दाबा, नवीन तारखा आणि फाईल जोडा आणि सबमिट करा. नवीन आवृत्तीही त्याच मंजुरींमधून जाते.
- rejected | lane: creator | col: 3 | icon: bi-x-octagon | color: #dc2626 | kind: exception | from: state-check | to: create | screen: resubmit-rejected
  title: नामंजूर करून परत पाठवले
  status: Rejected
  text: कोणताही मंजुरी देणारा कारण देऊन नामंजूर करू शकतो. ते तयार करणाऱ्याकडे परत येते, ते दुरुस्त करून **Resubmit Document** दाबतात. मंजुरी पुन्हा पहिल्या टप्प्यापासून सुरू होते.
:::

::: section statuses
title: तुम्हाला दिसणारे सर्व स्टेटस
routes: 
for: 
roles: 
designations: 
kind: statuses
source-hash: 39554ce09d1e3496
confidence: ok

- draft | color: #64748b
  label: Draft
  text: जतन केले पण पाठवले नाही. फक्त तयार करणारेच ते पाहू आणि बदलू शकतात.
- pending-state | color: #d97706
  label: Pending State
  text: State मंजुरी देणाऱ्याची वाट पाहत आहे.
- pending-central | color: #d97706
  label: Pending Central
  text: Central मंजुरी देणाऱ्याची वाट पाहत आहे.
- pending-government | color: #d97706
  label: Pending Government
  text: Government मंजुरी देणाऱ्याची वाट पाहत आहे.
- approved | color: #16a34a
  label: Approved
  text: सर्व आवश्यक मंजुरी पूर्ण झाल्या.
- rejected | color: #dc2626
  label: Rejected
  text: कारणासह तयार करणाऱ्याकडे परत पाठवले. दुरुस्त करून पुन्हा सबमिट करा.
- valid | color: #16a34a
  label: Valid
  text: मंजूर आहे आणि मुदतीची तारीख अजून लांब आहे.
- expiring | color: #f59e0b
  label: Expiring soon
  text: मुदतीची तारीख रिमाइंडरच्या दिवसांच्या आत आली आहे. आताच नूतनीकरण सुरू करा.
- expired | color: #b91c1c
  label: Expired
  text: मुदतीची तारीख उलटून गेली. शक्य तितक्या लवकर नूतनीकरण करा.
- superseded | color: #475569
  label: Superseded
  text: जुनी आवृत्ती. मंजूर झालेल्या नवीन आवृत्तीने तिची जागा घेतली आहे.
:::

::: section roles
title: कोण काय करते
routes: 
for: 
roles: 
designations: 
kind: roles
source-hash: e2d9062904850220
confidence: ok

तुमचे कार्ड हायलाइट केलेले असते. तुमच्या पदाला (designation) परवानगी असलेल्या स्क्रीनच तुम्हाला दिसतात.

- creator | color: #0b6b3a
  title: प्रमाणपत्र तयार करणारे
  - प्रमाणपत्रे जोडणे आणि फाईल्स अपलोड करणे
  - नामंजूर प्रमाणपत्रे दुरुस्त करून पुन्हा सबमिट करणे
  - मुदत संपण्यापूर्वी प्रमाणपत्रांचे नूतनीकरण करणे
- approvers | color: #d97706
  title: State, Central आणि Government मंजुरी देणारे
  - तुमच्या टप्प्यावर थांबलेली प्रमाणपत्रे तपासणे
  - मंजूर करणे, किंवा कारणासह नामंजूर करणे
  - तुमच्या टप्प्यावर असताना फाईल्स जोडणे किंवा काढणे
- watcher | color: #2563eb
  title: Compliance watcher (व्यवस्थापन)
  - प्रत्येक राज्यातील प्रत्येक प्रमाणपत्र पाहणे
  - डॅशबोर्ड आणि अहवाल वाचणे
  - प्रत्येक सूचना मिळवणे
- admin | color: #374151 | roles: Admin, SuperAdmin
  title: Compliance प्रशासक
  - डॉक्युमेंट प्रकार तयार करणे आणि त्यांचे फील्ड निवडणे
  - मंजुरी देणारी पदे आणि टप्पे निवडणे
  - रिमाइंडरचे दिवस ठरवणे
:::

::: section faq
title: अडचणी आणि उत्तरे
routes: 
for: 
roles: 
designations: 
kind: faq
source-hash: a84d00719485615d
confidence: ok

- rejected-what-now | popular: true
  q: माझे प्रमाणपत्र नामंजूर झाले. आता काय करू?
  a: ते उघडा आणि लाल बॉक्समधील कारण वाचा. **Edit & Resubmit** दाबा, दुरुस्ती करा आणि **Resubmit Document** दाबा. मंजुरी पुन्हा पहिल्या टप्प्यापासून सुरू होते.
- renew-missing | popular: true
  q: माझ्या प्रमाणपत्रावर Renew दिसत नाही
  a: **Renew** फक्त सध्याच्या, **Approved** आवृत्तीवर दिसते, आणि तेही दुसरे नूतनीकरण आधीच उघडे नसेल तेव्हाच. तुम्हाला प्रमाणपत्रांवर Entry हक्कही हवा.
- not-approver
  q: Approvals पेजवर "You are not an approver" दिसते
  a: **Certificate Configuration** पेजवर तुमचे पद मंजुरी देणारे म्हणून निवडलेले नाही. तुमच्या प्रशासकाला विचारा.
- submit-refused
  q: Submit Document एक संदेश दाखवते आणि पाठवत नाही
  a: आवश्यक फील्ड रिकामे असेल, फाईल खूप मोठी असेल, किंवा आवश्यक मंजुरी टप्प्याला अजून मंजुरी देणारा नसेल. संदेश वाचा, दुरुस्त करा आणि पुन्हा **Submit Document** दाबा.
- old-version
  q: यादीत जुनी आवृत्ती का दिसते?
  a: **Current only** टिक केलेले असेल तेव्हाच फक्त सध्याच्या आवृत्त्या दिसतात. जुन्या आवृत्त्याही पाहण्यासाठी टिक काढा.
:::

::: section dashboard
title: Compliance Dashboard वाचणे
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

**ही स्क्रीन कशासाठी आहे**
**Compliance Dashboard** किती प्रमाणपत्रे वैध आहेत, किती लवकर संपणार आहेत, किती थांबलेली आहेत आणि तुम्हाला काय करायचे आहे ते दाखवतो. यात तीन व्ह्यू आहेत: तयार करणाऱ्यांसाठी **My documents**, मंजुरी देणाऱ्यांसाठी **Approvals** आणि watcher व प्रशासकांसाठी **Management**.

1. एकापेक्षा जास्त व्ह्यू दिसत असल्यास वर **My documents**, **Approvals** किंवा **Management** निवडा.
2. आकडे कमी करण्यासाठी **State** किंवा **Document type** निवडा. **Approvals** व्ह्यूमध्ये **Validity** दिसत नाही. सर्व पुन्हा पाहण्यासाठी **Clear filters** दाबा.
3. **Valid**, **Expiring soon**, **Expired** आणि **Pending approval** यांसारखी कार्डे वाचा. कार्डवर टॅप केल्यास त्याची यादी उघडते.
4. **Certificate Health** वैध प्रमाणपत्रांचा हिस्सा दाखवते. **Validity Trend** पुढच्या 6 महिन्यांत दर महिन्याला किती संपतील ते दाखवते.
5. खाली **Needs my attention** (किंवा **Certificates requiring attention**) संपलेली, लवकर संपणारी आणि परत आलेली प्रमाणपत्रे दाखवते. **Approvals** व्ह्यूमध्ये **Waiting for my approval** तुमची रांग **Review** बटणासह दाखवते.

> Tip: **Management** व्ह्यूमध्ये **Approval pipeline** आणि **State-wise status** तक्ताही दिसतो.

## नेहमीच्या अडचणी

- **डॅशबोर्डवर फक्त एकच व्ह्यू दिसतो.** तुमच्या पदाला परवानगी असलेले व्ह्यूच दिसतात.
- **सगळे आकडे शून्य आहेत.** तुमचे फिल्टर खूप मर्यादित असू शकतात. **Clear filters** दाबा.
:::

::: section add-certificate
title: नवीन प्रमाणपत्र जोडणे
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

**ही स्क्रीन कशासाठी आहे**
**Certificates** पेजवरील **Add New Document / Request** फॉर्म वापरून परवाना किंवा प्रमाणपत्र नोंदवा आणि मंजुरीसाठी पाठवा.

1. **Document / Application Type** मध्ये प्रकार निवडा. फॉर्म बदलतो आणि या प्रकाराला लागणारी फील्डच दाखवतो. आवश्यक फील्डवर लाल तारा असतो.
2. फील्ड भरा, उदा. **State**, **Region**, **HQ**, **Entity (dealer)**, **Specialty**, **Date of Issue**, **Date of Expiry** आणि **Reminder Days**. आधी State, मग Region, मग HQ निवडा.
3. **Upload Doc** खाली **Upload A File** वर टॅप करा किंवा फाईल बॉक्समध्ये ओढून सोडा. गरज असल्यास **Remarks / Notes** लिहा.
4. मंजुरीसाठी पाठवण्यासाठी **Submit Document** दाबा, किंवा नंतर पूर्ण करण्यासाठी **Save as draft** दाबा. **Clear Form** फॉर्म रिकामा करतो.
5. तुमची नवीन नोंद उजवीकडे **Submitted Records & Status** खाली दिसते. ती पाहत राहण्यासाठी **Details** वर टॅप करा.

> Tip: त्या प्रकाराला मंजुरी लागत नसेल तर सबमिट करताच प्रमाणपत्र मंजूर होते.

## फील्डची माहिती

| फील्ड | काय भरायचे |
|---|---|
| **Document / Application Type** | प्रमाणपत्राचा प्रकार. आवश्यक. |
| **Entity (dealer)** | डीलरचे नाव किंवा कोड टाइप करा आणि यादीतून निवडा. |
| **Date of Expiry** | वैध असलेला शेवटचा दिवस. रिमाइंडर या तारखेपासून मागे मोजले जातात. |
| **Reminder Days** | मुदतीच्या किती दिवस आधी रिमाइंडर सुरू व्हावा. |
| **Upload Doc** | PDF, JPG, PNG, WEBP, DOC किंवा DOCX, प्रत्येकी 10 MB पर्यंत. |

## नेहमीच्या अडचणी

- **मला फॉर्म दिसत नाही.** जोडण्यासाठी प्रमाणपत्रांवर Entry हक्क लागतो. तुमच्या प्रशासकाला विचारा.
- **फाईल स्वीकारली गेली नाही.** यादीतील फाईल प्रकारांपैकी एक, 10 MB पर्यंत, वापरा.
- **अपलोड किंवा सबमिट अयशस्वी झाले.** तुमचे काम ड्राफ्ट म्हणून जतन झालेले असते. पुन्हा **Submit Document** दाबा.
:::

::: section certificate-list
title: प्रमाणपत्रे शोधणे आणि व्यवस्थापित करणे
routes: /Compliance/Certificates
for: 
roles: 
designations: 
screenshot: certificate-list.png
screenshot-phone: certificate-list.phone.jpg
minutes: 2
source-hash: 568b8338a58219ee
confidence: ok

**ही स्क्रीन कशासाठी आहे**
फॉर्मच्या खाली **Certificates** पेज तुम्ही पाहू शकता ती सर्व प्रमाणपत्रे त्यांच्या तारखा, फाईल आणि स्टेटससह दाखवते.

1. फिल्टर वापरा: **Document type**, **State**, **Status** आणि **Validity**.
2. **Current only** जुन्या आवृत्त्या लपवते. **Mine** फक्त तुम्ही जोडलेली प्रमाणपत्रे दाखवते.
3. **Status** कॉलममध्ये मंजुरीचा स्टेटस पाहा. मंजूर झालेल्यांसाठी **Valid**, **Expiring soon** किंवा **Expired** देखील दिसते.
4. फाईल उघडण्यासाठी **Uploaded Doc** मधील फाईलच्या नावावर टॅप करा.
5. तपशील उघडण्यासाठी **View** दाबा. **Draft** किंवा **Rejected** प्रमाणपत्र बदलण्यासाठी **Edit** दाबा.
6. आणखी पर्यायांसाठी तीन ठिपक्यांवर टॅप करा: **Renew**, **History** आणि **Delete draft**.

> Careful: **Delete draft** ड्राफ्ट आणि त्याच्या फाईल्स काढून टाकते. ते परत आणता येत नाही.

## नेहमीच्या अडचणी

- **"No certificates match these filters" असे येते.** **Clear filters** दाबा.
- **Edit बटण दिसत नाही.** **Draft** किंवा **Rejected** प्रमाणपत्र फक्त तयार करणारेच बदलू शकतात. इतर फक्त पाहू शकतात.
:::

::: section certificate-details
title: प्रमाणपत्राचा तपशील पाहणे
routes: /Compliance/Certificates/{id}
for: 
roles: 
designations: 
screenshot: certificate-details.png
screenshot-phone: certificate-details.phone.jpg
minutes: 2
source-hash: 941cdf1fa985d8d6
confidence: ok

**ही स्क्रीन कशासाठी आहे**
**Certificate Details** स्क्रीन एका प्रमाणपत्राबद्दल सर्व काही दाखवते: त्याचा स्टेटस, मंजुरीत ते कुठे आहे, त्याच्या फाईल्स आणि आधीच्या सर्व आवृत्त्या.

1. यादीतील **View** किंवा नोंदीच्या कार्डवरील **Details** ने प्रमाणपत्र उघडा.
2. वर स्टेटस, वैधता आणि किती दिवस उरले (किंवा किती दिवस उशीर) ते पाहा.
3. **Approval progress** त्या प्रकाराला लागणारा प्रत्येक टप्पा आणि कोणते पूर्ण झाले ते दाखवते.
4. **Details** तारखा आणि ठिकाण दाखवते. **Files** अपलोड केलेल्या फाईल्स दाखवते: उघडण्यासाठी एकावर टॅप करा.
5. **Approver comments** प्रत्येक मंजुरी देणाऱ्याने काय लिहिले ते दाखवते. Government टप्प्यावर **Check list** आणि **Fee receipt no** देखील दिसतात.
6. **Version history** सर्व आवृत्त्या (पहिली आणि नूतनीकरणे) दाखवते. **Activity** प्रत्येक पायरी वेळ आणि व्यक्तीसह दाखवते.
7. खाली बटणे दिसल्यास वापरा: **Edit draft**, **Edit & Resubmit**, **Renew**, **Delete draft**, किंवा मंजुरी देणाऱ्यासाठी **Review**.

## नेहमीच्या अडचणी

- **मला "Earlier version" दिसते.** या आवृत्तीची जागा नवीन आवृत्तीने घेतली आहे. **Go to the current version** वर टॅप करा.
- **"Could not load this certificate" असे येते.** तुमच्या राज्याला किंवा पदाला ते दिसत नसेल.
:::

::: section resubmit-rejected
title: नामंजूर प्रमाणपत्र दुरुस्त करून पुन्हा सबमिट करणे
routes: /Compliance/Certificates, /Compliance/Certificates/{id}
for: 
roles: 
designations: 
minutes: 2
source-hash: adf7ef63fee128e4
confidence: ok

**ही स्क्रीन कशासाठी आहे**
मंजुरी देणाऱ्याने तुमचे प्रमाणपत्र नामंजूर केल्यास ते कारण आणि सूचनेसह तुमच्याकडे परत येते. ते दुरुस्त करून पुन्हा पाठवा.

1. सूचना उघडा, किंवा **Rejected** स्टेटस असलेले प्रमाणपत्र शोधा.
2. लाल **Rejected at** बॉक्स वाचा. त्यात टप्पा आणि कारण दिसते.
3. **Edit & Resubmit** (तपशील पेजवर) किंवा **Edit** (यादीत) दाबा. तुमच्या माहितीसह फॉर्म उघडतो.
4. फील्ड दुरुस्त करा. चुकीची फाईल कचरापेटीच्या आयकॉनने काढा आणि योग्य फाईल अपलोड करा.
5. **Resubmit Document** दाबा. मंजुरी पुन्हा पहिल्या टप्प्यापासून सुरू होते.

## नेहमीच्या अडचणी

- **मला प्रमाणपत्र बदलता येत नाही.** नामंजूर प्रमाणपत्र फक्त ते तयार करणारेच बदलू शकतात.
:::

::: section renew-certificate
title: मुदत संपण्यापूर्वी प्रमाणपत्राचे नूतनीकरण करणे
routes: /Compliance/Certificates, /Compliance/Certificates/{id}
for: ComplianceCertificates.Entry
roles: 
designations: 
minutes: 2
source-hash: ab8cb9581d517e29
confidence: ok

**ही स्क्रीन कशासाठी आहे**
नूतनीकरणाने मंजूर प्रमाणपत्राची नवीन आवृत्ती तयार होते. नूतनीकरण पूर्ण मंजूर होईपर्यंत जुनी आवृत्तीच वैध राहते.

1. प्रमाणपत्र शोधा. **Expiring soon** आणि **Expired** प्रमाणपत्रे डॅशबोर्डवरही दिसतात.
2. तपशील पेजवर **Renew** दाबा, किंवा यादीत तीन ठिपक्यांवर टॅप करून **Renew** निवडा.
3. प्रकार, ठिकाण, entity आणि specialty आधीच भरलेला फॉर्म उघडतो. पिवळा बॉक्स **Renewal of** आणि आधीची मुदतीची तारीख दाखवतो.
4. नवीन **Date of Issue** आणि **Date of Expiry** भरा आणि नवीन प्रमाणपत्राची फाईल अपलोड करा.
5. **Submit Document** दाबा. नूतनीकरणही आधीसारख्याच मंजुरींमधून जाते.

> Tip: नूतनीकरण मंजूर झाल्यावर तीच सध्याची आवृत्ती होते आणि जुनी **Superseded** म्हणून दिसते.

## नेहमीच्या अडचणी

- **Renew बटण दिसत नाही.** एखादे नूतनीकरण आधीच उघडे असेल, किंवा ही सध्याची मंजूर आवृत्ती नसेल.
- **मी चुकून नूतनीकरण सुरू केले.** ते उघडा आणि **Delete draft** वापरा.
:::

::: section approvals-list
title: माझ्या मंजुरीसाठी थांबलेली प्रमाणपत्रे पाहणे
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

**ही स्क्रीन कशासाठी आहे**
**Approvals** पेज तुमच्या टप्प्यावर थांबलेली प्रमाणपत्रे आणि तुम्ही मंजूर किंवा नामंजूर केलेली प्रमाणपत्रे दाखवते.

1. तुमच्या टप्प्याचा टॅब निवडा: **State**, **Central** किंवा **Government**. तुमचे पद मंजुरी देते तेच टप्पे दिसतात. आकडा किती थांबलेली आहेत ते दाखवतो.
2. **Pending**, **Approved by me** किंवा **Rejected by me** निवडा.
3. यादी तपासा: **Submitted On**, **Age** (थांबलेले दिवस), **Created By** आणि ते **New** आहे की नूतनीकरण.
4. थांबलेले प्रमाणपत्र उघडण्यासाठी **Review** दाबा. इतर यादीत पाहण्यासाठी **View** दाबा.

## नेहमीच्या अडचणी

- **"You are not an approver" असे येते.** तुमचे पद कोणत्याही टप्प्यासाठी निवडलेले नाही. तुमच्या प्रशासकाला विचारा.
- **यादी रिकामी आहे.** सध्या तुमच्या टप्प्यावर काहीही थांबलेले नाही.
:::

::: section review-approve
title: प्रमाणपत्र तपासून मंजूर करणे
routes: /Compliance/Approvals/{id}
for: 
roles: 
designations: 
screenshot: review-approve.png
screenshot-phone: review-approve.phone.jpg
minutes: 3
source-hash: 5da56afd65ae8a55
confidence: ok

**ही स्क्रीन कशासाठी आहे**
तपासणी स्क्रीन (**State Approval**, **Central Approval** किंवा **Government Approval**) सबमिट केलेला तपशील फक्त वाचण्यासाठी दाखवते. तुम्ही टिप्पणी लिहून मंजूर किंवा नामंजूर करता.

1. यादी, डॅशबोर्ड किंवा सूचनेतून **Review** ने प्रमाणपत्र उघडा.
2. तपशील तपासा आणि डोळ्याच्या आयकॉनने प्रत्येक फाईल उघडून पाहा. ते तुमच्या टप्प्यावर असताना फाईल काढू किंवा दुसरी अपलोड करू शकता.
3. आधीच्या टप्प्यांच्या टिप्पण्या वाचा. तुमच्या टप्प्याच्या टिप्पणी बॉक्समध्ये तुमची टिप्पणी लिहा.
4. **Government Approval** टप्प्यावर **CHECK LIST** आणि **FEE RECEIPT** क्रमांकही भरा.
5. मंजूर करण्यासाठी **Approve** (आणखी टप्पे आहेत) किंवा **Approve & Complete** (हा शेवटचा टप्पा आहे) दाबा.
6. नाकारण्यासाठी **Reject** दाबा, **Reason** लिहा आणि पुन्हा **Reject** दाबा. ते तयार करणाऱ्याकडे परत जाते.

> Careful: नामंजूर केल्यानंतर तयार करणारे पुन्हा सबमिट करतात आणि सर्व आवश्यक टप्पे सुरुवातीपासून पुन्हा मंजुरी देतात.

## नेहमीच्या अडचणी

- **"This certificate is not waiting for your approval" असे येते.** ते पुढे गेले असेल किंवा तुम्ही मंजुरी देत नाही अशा टप्प्यावर असेल. **Open its details** वर टॅप करा.
- **"Enter the reason for rejecting" असे येते.** कारण आवश्यक आहे.
:::

::: section reports
title: Compliance Reports वापरणे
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

**ही स्क्रीन कशासाठी आहे**
**Compliance Reports** पाच याद्या देते. त्या फिल्टर करून Excel म्हणून डाउनलोड करता येतात.

1. टॅब निवडा: **Certificate register**, **Expiry**, **Pending approvals**, **Approval turnaround** किंवा **Renewal history**.
2. फिल्टर लावा: **Document type**, **State**, **Created by**, **Date range on**, **From** आणि **To**. Register मध्ये **Status**, **Validity** आणि **Include old versions** देखील आहेत. **Expiry** मध्ये **Next 30 days**, **Next 60 days**, **Next 90 days** किंवा **Already expired** निवडा.
3. ओळींची संख्या आणि **Valid**, **Expiring soon**, **Pending** यांसारख्या बेरजा वाचा.
4. ओळींमध्ये शोधा, मग यादी डाउनलोड करण्यासाठी **Excel** दाबा. **Copy**, **CSV**, **PDF** आणि **Print** देखील चालतात.

> Tip: Register च्या Excel फाईलमध्ये स्क्रीनपेक्षा जास्त कॉलम असतात.

## नेहमीच्या अडचणी

- **"Showing the first ... rows" असे येते.** अहवाल खूप मोठा आहे. फिल्टर कमी करा.
- **From आणि To तारखा स्वीकारल्या जात नाहीत.** From तारीख To तारखेच्या आधी असावी.
:::

::: section notifications
title: Compliance सूचना आणि घंटी
routes: /Compliance/Notifications
for: 
roles: 
designations: 
screenshot: notifications.png
screenshot-phone: notifications.phone.jpg
minutes: 1
source-hash: 70db8804e05b9e8d
confidence: ok

**ही स्क्रीन कशासाठी आहे**
**Compliance Notifications** तुमच्या मंजुरीच्या विनंत्या, निर्णय आणि मुदतीचे रिमाइंडर दाखवते. ॲपच्या वरची घंटी न वाचलेल्या Publicity आणि Compliance सूचना एकत्र मोजते.

1. घंटीवर टॅप करा. न वाचलेल्या Publicity सूचना नसल्यास ती **Compliance Notifications** उघडते.
2. न वाचलेल्या सूचना ठिपक्याने हायलाइट केलेल्या असतात. बाकी लपवण्यासाठी **Unread only** चालू करा.
3. एखाद्या सूचनेवर टॅप करा. मंजुरीची विनंती तपासणी स्क्रीन उघडते, इतर सूचना प्रमाणपत्र उघडतात.
4. संख्या साफ करण्यासाठी **Mark all read** दाबा.

## नेहमीच्या अडचणी

- **"No notifications yet" असे येते.** तुमच्या प्रमाणपत्रांवर अजून काहीही घडलेले नाही.
- **घंटीने Publicity उघडले.** आधी Publicity सूचना वाचा, किंवा Compliance मेनू उघडून सूचनांचे पेज निवडा.
:::

::: section document-types
title: डॉक्युमेंट प्रकार आणि specialty ठरवणे
routes: /Compliance/DocumentTypes
for: 
roles: 
designations: 
screenshot: document-types.png
screenshot-phone: document-types.phone.jpg
minutes: 3
source-hash: 2839cfd923f0448a
confidence: ok

**ही स्क्रीन कशासाठी आहे**
प्रशासक **Document Types** वापरून प्रमाणपत्राचा प्रत्येक प्रकार तयार करतात आणि त्याच्या फॉर्मवर कोणती फील्ड दिसावीत ते निवडतात. **Specialties** टॅबमध्ये Specialty यादी असते.

1. **Add Document Type** दाबा.
2. **Name**, **Description** आणि **Default Reminder Days** भरा.
3. **Fields on the certificate form** खाली फॉर्मला लागणाऱ्या प्रत्येक फील्डसाठी **Show** चालू करा, आणि भरणे आवश्यक असलेल्या फील्डसाठी **Required** चालू करा.
4. **Status** Active ठेवा आणि **Save Document Type** दाबा.
5. यादीत बदलण्यासाठी पेन्सिल, बंद किंवा चालू करण्यासाठी स्विच आणि काढण्यासाठी कचरापेटी वापरा.
6. **Specialties** टॅबवर **New specialty** टाइप करा आणि **Add** दाबा. नाव बदलण्यासाठी पेन्सिल आणि बंद करण्यासाठी स्विच वापरा.

> Careful: प्रमाणपत्रांमध्ये आधीच वापरलेला प्रकार काढता येत नाही. त्याऐवजी तो बंद करा.

## नेहमीच्या अडचणी

- **Required चालू करता येत नाही.** आधी **Show** चालू करा.
- **Region किंवा HQ चालू केल्यावर State पण चालू झाले.** Region एका State मध्ये आणि HQ एका Region मध्ये निवडले जाते, म्हणून वरची पातळी लागते.
:::

::: section configuration
title: मंजुरी देणारे, टप्पे आणि रिमाइंडर निवडणे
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

**ही स्क्रीन कशासाठी आहे**
प्रशासक **Certificate Configuration** वापरून कोण मंजुरी देईल, आणि प्रत्येक डॉक्युमेंट प्रकाराला कोणत्या मंजुरी व किती रिमाइंडर दिवस लागतील ते निवडतात.

1. **Approval & notification settings** खाली **State approver**, **Central approver**, **Government approver** आणि **Compliance watcher** पदे निवडा. एका पदाकडे एकापेक्षा जास्त टप्पे असू शकतात.
2. ऐच्छिक: **Limit State approver to states** खाली State मंजुरी देणारे पाहतील ती राज्ये टॅप करा. काहीच न निवडल्यास सर्व राज्ये.
3. **Save Settings** दाबा. **Discard** तुमचे बदल रद्द करते.
4. **Approvals and reminders by document type** मध्ये एखाद्या प्रकाराची पेन्सिल दाबा. त्याला लागणाऱ्या मंजुरींसाठी **State**, **Central** आणि **Government** टिक करा आणि **Reminder Days** ठरवा.
5. ओळ जतन करण्यासाठी टिक चिन्ह दाबा. प्रकार सक्रिय किंवा निष्क्रिय करण्यासाठी स्विच वापरा.

> Tip: बदल यापुढे सबमिट होणाऱ्या प्रमाणपत्रांनाच लागू होतात. आधीच मंजुरीत असलेली प्रमाणपत्रे त्यांच्या जुन्या मार्गानेच जातात.

## नेहमीच्या अडचणी

- **एखाद्या टप्प्याला मंजुरी देणारा नसल्याने Submit नाकारले जाते.** त्या टप्प्यासाठी पद निवडा आणि जतन करा.
- **एकही बॉक्स टिक नसलेल्या प्रकाराचे काय होते?** त्याची प्रमाणपत्रे सबमिट करताच मंजूर होतात.
:::
