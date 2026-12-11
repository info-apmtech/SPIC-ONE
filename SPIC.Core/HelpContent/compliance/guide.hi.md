---
module: compliance
title: Compliance (लाइसेंस और प्रमाणपत्र)
icon: bi-shield-check
order: 70
language: hi
category: प्रशासन
note: नया मॉड्यूल: लाइसेंस, प्रमाणपत्र, मंज़ूरी, नवीनीकरण और समाप्ति रिमाइंडर ट्रैक करें
meta-source-hash: ddb6ac0d63542c69
---

::: section overview
title: यह मॉड्यूल आपके लिए क्या करता है
routes: 
for: 
roles: 
designations: 
kind: overview
source-hash: 98479005282cdeb8
confidence: ok

हर लाइसेंस और प्रमाणपत्र (जैसे AV Van License या बीमा प्रमाणपत्र) एक ही जगह रखें। उसे तारीखों और फ़ाइल के साथ जोड़ें, मंज़ूरी लें, और समाप्ति से पहले उसका नवीनीकरण करें। समाप्ति की तारीख पास आने पर ऐप आपको याद दिलाता है।

- record | icon: bi-file-earmark-plus | color: #0b6b3a
  title: प्रमाणपत्र जोड़ें
  text: डॉक्यूमेंट का प्रकार चुनें, तारीखें भरें और फ़ाइल अपलोड करें।
- approve | icon: bi-shield-check | color: #d97706
  title: तीन तक मंज़ूरियाँ
  text: State, Central और Government मंज़ूरी देने वाले जाँचते हैं, सिर्फ़ वही चरण जो उस प्रकार को चाहिए।
- renew | icon: bi-arrow-repeat | color: #2563eb
  title: रिमाइंडर और नवीनीकरण
  text: समाप्ति से पहले रिमाइंडर आता है। नवीनीकरण करने पर नया संस्करण भी उन्हीं मंज़ूरियों से गुज़रता है।
:::

::: section flow
title: प्रमाणपत्र कैसे आगे बढ़ता है, और कौन काम करता है
routes: 
for: 
roles: 
designations: 
kind: flow
source-hash: bf8bfbaacc21b6b0
confidence: ok

हर पंक्ति एक व्यक्ति है और हर बॉक्स एक चरण। अगर किसी डॉक्यूमेंट प्रकार को कोई चरण नहीं चाहिए, तो प्रमाणपत्र सीधे अगले चरण पर जाता है। किसी चरण पर क्या होता है देखने के लिए उस पर टैप करें।

- creator | type: lane | color: #0b6b3a
  title: बनाने वाले
  sub: प्रमाणपत्र जोड़ते और नवीनीकरण करते हैं
- state | type: lane | color: #0d9488
  title: State मंज़ूरी देने वाले
  sub: पहली जाँच
- central | type: lane | color: #2563eb
  title: Central मंज़ूरी देने वाले
  sub: मुख्य कार्यालय
- government | type: lane | color: #7c3aed
  title: Government मंज़ूरी देने वाले
  sub: अंतिम चरण
- create | lane: creator | col: 1 | icon: bi-pencil-square | color: #64748b | next: state-check | screen: add-certificate
  title: जोड़ें और सबमिट करें
  status: Draft
  text: फ़ॉर्म भरें और **Submit Document** दबाएँ। **Save as draft** दबाने पर यह सिर्फ़ आपके लिए सेव होता है।
- state-check | lane: state | col: 2 | icon: bi-geo-alt | color: #d97706 | next: central-check | return: create | screen: review-approve
  title: State मंज़ूरी
  status: Pending State
  text: State मंज़ूरी देने वाले विवरण और फ़ाइल जाँचते हैं, टिप्पणी लिखते हैं और मंज़ूर या अस्वीकार करते हैं।
- central-check | lane: central | col: 3 | icon: bi-building | color: #d97706 | next: government-check | return: create | screen: review-approve
  title: Central मंज़ूरी
  status: Pending Central
  text: इसके बाद मुख्य कार्यालय में Central मंज़ूरी देने वाले इसे जाँचते हैं।
- government-check | lane: government | col: 4 | icon: bi-bank | color: #d97706 | next: approved | return: create | screen: review-approve
  title: Government मंज़ूरी
  status: Pending Government
  text: Government मंज़ूरी देने वाले **CHECK LIST** और **FEE RECEIPT** नंबर भी भरते हैं।
- approved | lane: creator | col: 5 | icon: bi-patch-check | color: #16a34a | next: renew | screen: certificate-details
  title: मंज़ूर
  status: Approved
  text: आख़िरी ज़रूरी मंज़ूरी देने वाले **Approve & Complete** दबाते हैं। अब प्रमाणपत्र अपनी समाप्ति की तारीख तक मान्य है।
- renew | lane: creator | col: 6 | icon: bi-arrow-repeat | color: #2563eb | screen: renew-certificate
  title: रिमाइंडर और नवीनीकरण
  status: Expiring soon
  text: समाप्ति की तारीख पास आने पर रिमाइंडर आता है। **Renew** दबाएँ, नई तारीखें और फ़ाइल जोड़ें और सबमिट करें। नया संस्करण भी उन्हीं मंज़ूरियों से गुज़रता है।
- rejected | lane: creator | col: 3 | icon: bi-x-octagon | color: #dc2626 | kind: exception | from: state-check | to: create | screen: resubmit-rejected
  title: अस्वीकार करके वापस भेजा
  status: Rejected
  text: कोई भी मंज़ूरी देने वाला कारण लिखकर अस्वीकार कर सकता है। यह बनाने वाले के पास वापस आता है, जो इसे ठीक करके **Resubmit Document** दबाते हैं। मंज़ूरी फिर से पहले चरण से शुरू होती है।
:::

::: section statuses
title: आपको दिखने वाले सभी स्टेटस
routes: 
for: 
roles: 
designations: 
kind: statuses
source-hash: 39554ce09d1e3496
confidence: ok

- draft | color: #64748b
  label: Draft
  text: सेव है पर भेजा नहीं गया। सिर्फ़ बनाने वाले इसे देख और बदल सकते हैं।
- pending-state | color: #d97706
  label: Pending State
  text: State मंज़ूरी देने वाले का इंतज़ार है।
- pending-central | color: #d97706
  label: Pending Central
  text: Central मंज़ूरी देने वाले का इंतज़ार है।
- pending-government | color: #d97706
  label: Pending Government
  text: Government मंज़ूरी देने वाले का इंतज़ार है।
- approved | color: #16a34a
  label: Approved
  text: सभी ज़रूरी मंज़ूरियाँ पूरी हो गईं।
- rejected | color: #dc2626
  label: Rejected
  text: कारण के साथ बनाने वाले को वापस भेजा गया। ठीक करके फिर से सबमिट करें।
- valid | color: #16a34a
  label: Valid
  text: मंज़ूर है और समाप्ति की तारीख अभी दूर है।
- expiring | color: #f59e0b
  label: Expiring soon
  text: समाप्ति की तारीख रिमाइंडर के दिनों के अंदर आ गई है। अभी नवीनीकरण शुरू करें।
- expired | color: #b91c1c
  label: Expired
  text: समाप्ति की तारीख निकल गई है। जितनी जल्दी हो सके नवीनीकरण करें।
- superseded | color: #475569
  label: Superseded
  text: पुराना संस्करण। एक नए, मंज़ूर संस्करण ने इसकी जगह ले ली है।
:::

::: section roles
title: कौन क्या करता है
routes: 
for: 
roles: 
designations: 
kind: roles
source-hash: e2d9062904850220
confidence: ok

आपका कार्ड हाइलाइट रहता है। आपको सिर्फ़ वही स्क्रीन दिखती हैं जिनकी अनुमति आपके पद (designation) को है।

- creator | color: #0b6b3a
  title: प्रमाणपत्र बनाने वाले
  - प्रमाणपत्र जोड़ना और फ़ाइलें अपलोड करना
  - अस्वीकार हुए प्रमाणपत्र ठीक करके फिर से सबमिट करना
  - समाप्ति से पहले प्रमाणपत्रों का नवीनीकरण करना
- approvers | color: #d97706
  title: State, Central और Government मंज़ूरी देने वाले
  - अपने चरण पर रुके प्रमाणपत्र जाँचना
  - मंज़ूर करना, या कारण के साथ अस्वीकार करना
  - अपने चरण पर रहते हुए फ़ाइलें जोड़ना या हटाना
- watcher | color: #2563eb
  title: Compliance watcher (प्रबंधन)
  - हर राज्य का हर प्रमाणपत्र देखना
  - डैशबोर्ड और रिपोर्ट पढ़ना
  - हर सूचना पाना
- admin | color: #374151 | roles: Admin, SuperAdmin
  title: Compliance प्रशासक
  - डॉक्यूमेंट प्रकार बनाना और उनके फ़ील्ड चुनना
  - मंज़ूरी देने वाले पद और चरण चुनना
  - रिमाइंडर के दिन तय करना
:::

::: section faq
title: समस्याएँ और जवाब
routes: 
for: 
roles: 
designations: 
kind: faq
source-hash: a84d00719485615d
confidence: ok

- rejected-what-now | popular: true
  q: मेरा प्रमाणपत्र अस्वीकार हो गया। अब क्या करूँ?
  a: उसे खोलें और लाल बॉक्स में लिखा कारण पढ़ें। **Edit & Resubmit** दबाएँ, सुधार करें और **Resubmit Document** दबाएँ। मंज़ूरी फिर से पहले चरण से शुरू होती है।
- renew-missing | popular: true
  q: मेरे प्रमाणपत्र पर Renew नहीं दिख रहा
  a: **Renew** सिर्फ़ मौजूदा, **Approved** संस्करण पर दिखता है, और तभी जब कोई नवीनीकरण पहले से खुला न हो। आपके पास प्रमाणपत्रों पर Entry अधिकार भी होना चाहिए।
- not-approver
  q: Approvals पेज पर "You are not an approver" दिखता है
  a: **Certificate Configuration** पेज पर आपका पद मंज़ूरी देने वाले के रूप में नहीं चुना गया है। अपने प्रशासक से पूछें।
- submit-refused
  q: Submit Document एक संदेश दिखाता है और भेजता नहीं
  a: कोई ज़रूरी फ़ील्ड खाली है, फ़ाइल बहुत बड़ी है, या किसी ज़रूरी मंज़ूरी चरण के लिए अभी कोई मंज़ूरी देने वाला नहीं है। संदेश पढ़ें, ठीक करें और फिर से **Submit Document** दबाएँ।
- old-version
  q: सूची में पुराना संस्करण क्यों दिखता है?
  a: **Current only** पर टिक होने पर ही सिर्फ़ मौजूदा संस्करण दिखते हैं। पुराने संस्करण भी देखने के लिए टिक हटाएँ।
:::

::: section dashboard
title: Compliance Dashboard पढ़ना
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

**यह स्क्रीन किसलिए है**
**Compliance Dashboard** दिखाता है कि कितने प्रमाणपत्र मान्य हैं, कितने जल्द समाप्त होंगे, कितने रुके हैं और आपको क्या करना है। इसमें तीन व्यू हैं: बनाने वालों के लिए **My documents**, मंज़ूरी देने वालों के लिए **Approvals** और watcher व प्रशासकों के लिए **Management**।

1. अगर एक से ज़्यादा व्यू दिखें, तो ऊपर **My documents**, **Approvals** या **Management** चुनें।
2. आँकड़े सीमित करने के लिए **State** या **Document type** चुनें। **Approvals** व्यू में **Validity** नहीं दिखता। सब फिर से देखने के लिए **Clear filters** दबाएँ।
3. **Valid**, **Expiring soon**, **Expired** और **Pending approval** जैसे कार्ड पढ़ें। किसी कार्ड पर टैप करने से उसकी सूची खुलती है।
4. **Certificate Health** मान्य प्रमाणपत्रों का हिस्सा दिखाता है। **Validity Trend** दिखाता है कि अगले 6 महीनों में हर महीने कितने समाप्त होंगे।
5. नीचे **Needs my attention** (या **Certificates requiring attention**) समाप्त, जल्द समाप्त होने वाले और लौटाए गए प्रमाणपत्र दिखाता है। **Approvals** व्यू में **Waiting for my approval** आपकी कतार **Review** बटन के साथ दिखाता है।

> Tip: **Management** व्यू में **Approval pipeline** और **State-wise status** तालिका भी दिखती है।

## आम समस्याएँ

- **डैशबोर्ड पर सिर्फ़ एक व्यू दिखता है।** आपको सिर्फ़ वही व्यू दिखते हैं जिनकी अनुमति आपके पद को है।
- **सारे आँकड़े शून्य हैं।** आपके फ़िल्टर बहुत सीमित हो सकते हैं। **Clear filters** दबाएँ।
:::

::: section add-certificate
title: नया प्रमाणपत्र जोड़ना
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

**यह स्क्रीन किसलिए है**
**Certificates** पेज पर **Add New Document / Request** फ़ॉर्म से लाइसेंस या प्रमाणपत्र दर्ज करें और मंज़ूरी के लिए भेजें।

1. **Document / Application Type** में प्रकार चुनें। फ़ॉर्म बदल जाता है और सिर्फ़ इस प्रकार के लिए ज़रूरी फ़ील्ड दिखाता है। ज़रूरी फ़ील्ड पर लाल तारा होता है।
2. फ़ील्ड भरें, जैसे **State**, **Region**, **HQ**, **Entity (dealer)**, **Specialty**, **Date of Issue**, **Date of Expiry** और **Reminder Days**। पहले State, फिर Region, फिर HQ चुनें।
3. **Upload Doc** के नीचे **Upload A File** पर टैप करें या फ़ाइल को बॉक्स में खींचकर छोड़ें। ज़रूरत हो तो **Remarks / Notes** लिखें।
4. मंज़ूरी के लिए भेजने को **Submit Document** दबाएँ, या बाद में पूरा करने के लिए **Save as draft** दबाएँ। **Clear Form** फ़ॉर्म खाली कर देता है।
5. आपकी नई एंट्री दाईं ओर **Submitted Records & Status** के नीचे दिखती है। उसे देखते रहने के लिए **Details** पर टैप करें।

> Tip: अगर उस प्रकार को मंज़ूरी की ज़रूरत नहीं है, तो सबमिट करते ही प्रमाणपत्र मंज़ूर हो जाता है।

## फ़ील्ड की जानकारी

| फ़ील्ड | क्या भरें |
|---|---|
| **Document / Application Type** | प्रमाणपत्र का प्रकार। ज़रूरी। |
| **Entity (dealer)** | डीलर का नाम या कोड टाइप करें और सूची से चुनें। |
| **Date of Expiry** | मान्य रहने का आख़िरी दिन। रिमाइंडर इसी तारीख से पीछे गिने जाते हैं। |
| **Reminder Days** | समाप्ति से कितने दिन पहले रिमाइंडर शुरू हो। |
| **Upload Doc** | PDF, JPG, PNG, WEBP, DOC या DOCX, हर एक 10 MB तक। |

## आम समस्याएँ

- **मुझे फ़ॉर्म नहीं दिखता।** जोड़ने के लिए प्रमाणपत्रों पर Entry अधिकार चाहिए। अपने प्रशासक से पूछें।
- **फ़ाइल स्वीकार नहीं हुई।** सूची के फ़ाइल प्रकारों में से कोई एक, 10 MB तक, इस्तेमाल करें।
- **अपलोड या सबमिट नहीं हो पाया।** आपका काम ड्राफ़्ट के रूप में सेव रहता है। फिर से **Submit Document** दबाएँ।
:::

::: section certificate-list
title: प्रमाणपत्र ढूँढना और संभालना
routes: /Compliance/Certificates
for: 
roles: 
designations: 
screenshot: certificate-list.png
screenshot-phone: certificate-list.phone.jpg
minutes: 2
source-hash: 568b8338a58219ee
confidence: ok

**यह स्क्रीन किसलिए है**
फ़ॉर्म के नीचे **Certificates** पेज वे सभी प्रमाणपत्र उनकी तारीखों, फ़ाइल और स्टेटस के साथ दिखाता है जिन्हें आप देख सकते हैं।

1. फ़िल्टर इस्तेमाल करें: **Document type**, **State**, **Status** और **Validity**।
2. **Current only** पुराने संस्करण छिपाता है। **Mine** सिर्फ़ आपके जोड़े प्रमाणपत्र दिखाता है।
3. **Status** कॉलम में मंज़ूरी का स्टेटस देखें। मंज़ूर प्रमाणपत्रों के लिए **Valid**, **Expiring soon** या **Expired** भी दिखता है।
4. फ़ाइल खोलने के लिए **Uploaded Doc** में फ़ाइल के नाम पर टैप करें।
5. विवरण खोलने के लिए **View** दबाएँ। **Draft** या **Rejected** प्रमाणपत्र बदलने के लिए **Edit** दबाएँ।
6. और विकल्पों के लिए तीन बिंदुओं पर टैप करें: **Renew**, **History** और **Delete draft**।

> Careful: **Delete draft** ड्राफ़्ट और उसकी फ़ाइलें हटा देता है। इसे वापस नहीं लाया जा सकता।

## आम समस्याएँ

- **"No certificates match these filters" आता है।** **Clear filters** दबाएँ।
- **Edit बटन नहीं दिखता है।** **Draft** या **Rejected** प्रमाणपत्र सिर्फ़ बनाने वाले ही बदल सकते हैं। बाकी सिर्फ़ देख सकते हैं।
:::

::: section certificate-details
title: प्रमाणपत्र का विवरण देखना
routes: /Compliance/Certificates/{id}
for: 
roles: 
designations: 
screenshot: certificate-details.png
screenshot-phone: certificate-details.phone.jpg
minutes: 2
source-hash: 941cdf1fa985d8d6
confidence: ok

**यह स्क्रीन किसलिए है**
**Certificate Details** स्क्रीन एक प्रमाणपत्र के बारे में सब कुछ दिखाती है: उसका स्टेटस, मंज़ूरी में वह कहाँ है, उसकी फ़ाइलें और पिछले सभी संस्करण।

1. सूची में **View** या एंट्री कार्ड पर **Details** से प्रमाणपत्र खोलें।
2. ऊपर स्टेटस, मान्यता और कितने दिन बचे हैं (या कितने दिन देर हुई) देखें।
3. **Approval progress** उस प्रकार के लिए ज़रूरी हर चरण और कौन से पूरे हुए, यह दिखाता है।
4. **Details** तारीखें और जगह दिखाता है। **Files** अपलोड की गई फ़ाइलें दिखाता है: खोलने के लिए किसी एक पर टैप करें।
5. **Approver comments** हर मंज़ूरी देने वाले ने जो लिखा वह दिखाता है। Government चरण पर **Check list** और **Fee receipt no** भी दिखते हैं।
6. **Version history** सभी संस्करण (पहला जारी और नवीनीकरण) दिखाता है। **Activity** हर कदम समय और व्यक्ति के साथ दिखाता है।
7. नीचे बटन दिखें तो इस्तेमाल करें: **Edit draft**, **Edit & Resubmit**, **Renew**, **Delete draft**, या मंज़ूरी देने वाले के लिए **Review**।

## आम समस्याएँ

- **मुझे "Earlier version" दिखता है।** इस संस्करण की जगह नया आ गया है। **Go to the current version** पर टैप करें।
- **"Could not load this certificate" आता है।** हो सकता है आपके राज्य या पद के लिए यह दिखाई न दे।
:::

::: section resubmit-rejected
title: अस्वीकार हुए प्रमाणपत्र को ठीक करके फिर से सबमिट करना
routes: /Compliance/Certificates, /Compliance/Certificates/{id}
for: 
roles: 
designations: 
minutes: 2
source-hash: adf7ef63fee128e4
confidence: ok

**यह स्क्रीन किसलिए है**
जब कोई मंज़ूरी देने वाला आपका प्रमाणपत्र अस्वीकार करता है, तो वह कारण और एक सूचना के साथ आपके पास वापस आता है। आप उसे ठीक करके फिर से भेजते हैं।

1. सूचना खोलें, या **Rejected** स्टेटस वाला प्रमाणपत्र ढूँढें।
2. लाल **Rejected at** बॉक्स पढ़ें। उसमें चरण और कारण दिखता है।
3. **Edit & Resubmit** (विवरण पेज पर) या **Edit** (सूची में) दबाएँ। आपके डेटा के साथ फ़ॉर्म खुलता है।
4. फ़ील्ड ठीक करें। गलत फ़ाइल को कूड़ेदान आइकन से हटाएँ और सही फ़ाइल अपलोड करें।
5. **Resubmit Document** दबाएँ। मंज़ूरी फिर से पहले चरण से शुरू होती है।

## आम समस्याएँ

- **मैं प्रमाणपत्र बदल नहीं पा रहा।** अस्वीकार हुआ प्रमाणपत्र सिर्फ़ उसे बनाने वाले ही बदल सकते हैं।
:::

::: section renew-certificate
title: समाप्ति से पहले प्रमाणपत्र का नवीनीकरण करना
routes: /Compliance/Certificates, /Compliance/Certificates/{id}
for: ComplianceCertificates.Entry
roles: 
designations: 
minutes: 2
source-hash: ab8cb9581d517e29
confidence: ok

**यह स्क्रीन किसलिए है**
नवीनीकरण से मंज़ूर प्रमाणपत्र का नया संस्करण बनता है। नवीनीकरण पूरी तरह मंज़ूर होने तक पुराना संस्करण ही मान्य रहता है।

1. प्रमाणपत्र ढूँढें। **Expiring soon** और **Expired** प्रमाणपत्र डैशबोर्ड पर भी दिखते हैं।
2. विवरण पेज पर **Renew** दबाएँ, या सूची में तीन बिंदुओं पर टैप करके **Renew** चुनें।
3. प्रकार, जगह, entity और specialty पहले से भरे हुए फ़ॉर्म खुलता है। एक पीला बॉक्स **Renewal of** और पिछली समाप्ति की तारीख दिखाता है।
4. नई **Date of Issue** और **Date of Expiry** भरें, और नए प्रमाणपत्र की फ़ाइल अपलोड करें।
5. **Submit Document** दबाएँ। नवीनीकरण भी पहले जैसी ही मंज़ूरियों से गुज़रता है।

> Tip: नवीनीकरण मंज़ूर होने पर वही मौजूदा संस्करण बन जाता है और पुराना **Superseded** दिखता है।

## आम समस्याएँ

- **Renew बटन नहीं दिख रहा।** हो सकता है कोई नवीनीकरण पहले से खुला हो, या यह मौजूदा मंज़ूर संस्करण न हो।
- **मैंने गलती से नवीनीकरण शुरू कर दिया।** उसे खोलें और **Delete draft** इस्तेमाल करें।
:::

::: section approvals-list
title: मेरी मंज़ूरी के लिए रुके प्रमाणपत्र देखना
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

**यह स्क्रीन किसलिए है**
**Approvals** पेज आपके चरण पर रुके प्रमाणपत्र, और आपके मंज़ूर या अस्वीकार किए प्रमाणपत्र दिखाता है।

1. अपने चरण का टैब चुनें: **State**, **Central** या **Government**। आपको सिर्फ़ वही चरण दिखते हैं जिनकी मंज़ूरी आपका पद देता है। संख्या बताती है कि कितने रुके हैं।
2. **Pending**, **Approved by me** या **Rejected by me** चुनें।
3. सूची जाँचें: **Submitted On**, **Age** (रुके हुए दिन), **Created By** और यह **New** है या नवीनीकरण।
4. रुका हुआ प्रमाणपत्र खोलने के लिए **Review** दबाएँ। बाकी सूचियों में देखने के लिए **View** दबाएँ।

## आम समस्याएँ

- **"You are not an approver" आता है।** आपका पद किसी भी चरण के लिए नहीं चुना गया है। अपने प्रशासक से पूछें।
- **सूची खाली है।** अभी आपके चरण पर कुछ भी रुका नहीं है।
:::

::: section review-approve
title: प्रमाणपत्र जाँचकर मंज़ूर करना
routes: /Compliance/Approvals/{id}
for: 
roles: 
designations: 
screenshot: review-approve.png
screenshot-phone: review-approve.phone.jpg
minutes: 3
source-hash: 5da56afd65ae8a55
confidence: ok

**यह स्क्रीन किसलिए है**
जाँच स्क्रीन (**State Approval**, **Central Approval** या **Government Approval**) सबमिट किया गया विवरण सिर्फ़ पढ़ने के लिए दिखाती है। आप टिप्पणी लिखकर मंज़ूर या अस्वीकार करते हैं।

1. सूची, डैशबोर्ड या किसी सूचना से **Review** द्वारा प्रमाणपत्र खोलें।
2. विवरण जाँचें और आँख वाले आइकन से हर फ़ाइल खोलकर देखें। जब तक यह आपके चरण पर है, आप कोई फ़ाइल हटा सकते हैं या दूसरी अपलोड कर सकते हैं।
3. पिछले चरणों की टिप्पणियाँ पढ़ें। अपने चरण के टिप्पणी बॉक्स में अपनी टिप्पणी लिखें।
4. **Government Approval** चरण पर **CHECK LIST** और **FEE RECEIPT** नंबर भी भरें।
5. मंज़ूर करने के लिए **Approve** (और चरण बाकी हैं) या **Approve & Complete** (यह आख़िरी चरण है) दबाएँ।
6. मना करने के लिए **Reject** दबाएँ, **Reason** लिखें और फिर से **Reject** दबाएँ। यह बनाने वाले के पास वापस जाता है।

> Careful: अस्वीकार करने के बाद बनाने वाले फिर से सबमिट करते हैं, और सभी ज़रूरी चरण शुरू से फिर मंज़ूरी देते हैं।

## आम समस्याएँ

- **"This certificate is not waiting for your approval" आता है।** यह आगे बढ़ गया है या ऐसे चरण पर है जिसकी मंज़ूरी आप नहीं देते। **Open its details** पर टैप करें।
- **"Enter the reason for rejecting" आता है।** कारण ज़रूरी है।
:::

::: section reports
title: Compliance Reports इस्तेमाल करना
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

**यह स्क्रीन किसलिए है**
**Compliance Reports** पाँच सूचियाँ देता है जिन्हें आप फ़िल्टर करके Excel के रूप में डाउनलोड कर सकते हैं।

1. एक टैब चुनें: **Certificate register**, **Expiry**, **Pending approvals**, **Approval turnaround** या **Renewal history**।
2. फ़िल्टर लगाएँ: **Document type**, **State**, **Created by**, **Date range on**, **From** और **To**। Register में **Status**, **Validity** और **Include old versions** भी हैं। **Expiry** में **Next 30 days**, **Next 60 days**, **Next 90 days** या **Already expired** चुनें।
3. पंक्तियों की संख्या और **Valid**, **Expiring soon**, **Pending** जैसे कुल योग पढ़ें।
4. पंक्तियों में खोजें, फिर सूची डाउनलोड करने के लिए **Excel** दबाएँ। **Copy**, **CSV**, **PDF** और **Print** भी काम करते हैं।

> Tip: Register की Excel फ़ाइल में स्क्रीन से ज़्यादा कॉलम होते हैं।

## आम समस्याएँ

- **"Showing the first ... rows" आता है।** रिपोर्ट बहुत बड़ी है। फ़िल्टर सीमित करें।
- **From और To तारीखें स्वीकार नहीं होतीं।** From तारीख To तारीख से पहले होनी चाहिए।
:::

::: section notifications
title: Compliance सूचनाएँ और घंटी
routes: /Compliance/Notifications
for: 
roles: 
designations: 
screenshot: notifications.png
screenshot-phone: notifications.phone.jpg
minutes: 1
source-hash: 70db8804e05b9e8d
confidence: ok

**यह स्क्रीन किसलिए है**
**Compliance Notifications** आपके मंज़ूरी अनुरोध, फ़ैसले और समाप्ति रिमाइंडर दिखाता है। ऐप के ऊपर की घंटी बिना पढ़ी Publicity और Compliance सूचनाएँ साथ में गिनती है।

1. घंटी पर टैप करें। अगर बिना पढ़ी Publicity सूचनाएँ नहीं हैं, तो यह **Compliance Notifications** खोलती है।
2. बिना पढ़ी सूचनाएँ एक बिंदु के साथ हाइलाइट रहती हैं। बाकी छिपाने के लिए **Unread only** चालू करें।
3. किसी सूचना पर टैप करें। मंज़ूरी का अनुरोध जाँच स्क्रीन खोलता है, बाकी सूचनाएँ प्रमाणपत्र खोलती हैं।
4. गिनती साफ़ करने के लिए **Mark all read** दबाएँ।

## आम समस्याएँ

- **"No notifications yet" आता है।** आपके प्रमाणपत्रों पर अभी कुछ नहीं हुआ है।
- **घंटी ने Publicity खोल दिया।** पहले Publicity सूचनाएँ पढ़ें, या Compliance मेनू खोलकर सूचनाओं का पेज चुनें।
:::

::: section document-types
title: डॉक्यूमेंट प्रकार और specialty तय करना
routes: /Compliance/DocumentTypes
for: 
roles: 
designations: 
screenshot: document-types.png
screenshot-phone: document-types.phone.jpg
minutes: 3
source-hash: 2839cfd923f0448a
confidence: ok

**यह स्क्रीन किसलिए है**
प्रशासक **Document Types** से हर तरह का प्रमाणपत्र बनाते हैं और चुनते हैं कि उसका फ़ॉर्म कौन से फ़ील्ड दिखाए। **Specialties** टैब में Specialty सूची रहती है।

1. **Add Document Type** दबाएँ।
2. **Name**, **Description** और **Default Reminder Days** भरें।
3. **Fields on the certificate form** के नीचे, फ़ॉर्म में चाहिए हर फ़ील्ड के लिए **Show** चालू करें, और जिन्हें भरना ज़रूरी है उनके लिए **Required** चालू करें।
4. **Status** को Active रहने दें और **Save Document Type** दबाएँ।
5. सूची में बदलने के लिए पेंसिल, बंद या चालू करने के लिए स्विच, और हटाने के लिए कूड़ेदान इस्तेमाल करें।
6. **Specialties** टैब पर **New specialty** टाइप करें और **Add** दबाएँ। नाम बदलने के लिए पेंसिल और बंद करने के लिए स्विच इस्तेमाल करें।

> Careful: जो प्रकार प्रमाणपत्रों में पहले से इस्तेमाल हुआ है उसे हटाया नहीं जा सकता। उसकी जगह उसे बंद करें।

## आम समस्याएँ

- **Required चालू नहीं हो रहा।** पहले **Show** चालू करें।
- **Region या HQ चालू करने पर State भी चालू हो गया।** Region एक State के अंदर और HQ एक Region के अंदर चुना जाता है, इसलिए ऊपर का स्तर चाहिए।
:::

::: section configuration
title: मंज़ूरी देने वाले, चरण और रिमाइंडर चुनना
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

**यह स्क्रीन किसलिए है**
प्रशासक **Certificate Configuration** से चुनते हैं कि कौन मंज़ूरी देगा, और हर डॉक्यूमेंट प्रकार को कौन सी मंज़ूरियाँ और कितने रिमाइंडर दिन चाहिए।

1. **Approval & notification settings** के नीचे **State approver**, **Central approver**, **Government approver** और **Compliance watcher** पद चुनें। एक पद के पास एक से ज़्यादा चरण हो सकते हैं।
2. वैकल्पिक: **Limit State approver to states** के नीचे वे राज्य टैप करें जो State मंज़ूरी देने वाले देखेंगे। कुछ न चुनने का मतलब सभी राज्य।
3. **Save Settings** दबाएँ। **Discard** आपके बदलाव रद्द करता है।
4. **Approvals and reminders by document type** में किसी प्रकार की पेंसिल दबाएँ। उसे चाहिए मंज़ूरियों के लिए **State**, **Central** और **Government** पर टिक करें, और **Reminder Days** तय करें।
5. पंक्ति सेव करने के लिए टिक का निशान दबाएँ। किसी प्रकार को सक्रिय या निष्क्रिय करने के लिए स्विच इस्तेमाल करें।

> Tip: बदलाव अब से सबमिट होने वाले प्रमाणपत्रों पर ही लागू होते हैं। जो प्रमाणपत्र पहले से मंज़ूरी में हैं, वे अपने पुराने रास्ते पर ही चलते हैं।

## आम समस्याएँ

- **किसी चरण का मंज़ूरी देने वाला न होने से Submit मना हो जाता है।** उस चरण के लिए एक पद चुनें और सेव करें।
- **जिस प्रकार पर कोई बॉक्स टिक नहीं, उसका क्या होता है?** उसके प्रमाणपत्र सबमिट करते ही मंज़ूर हो जाते हैं।
:::
