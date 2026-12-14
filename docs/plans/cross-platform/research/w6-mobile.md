ISSUES: 8 provable problems for a "translated captions over any app" design on phones and tablets (listed straight below); research itself complete, nothing blocked.

Date of research: 2026-12-05. OS versions shipping now: Android 17 (API 37, stable for Pixel 2026-06-16, S27) and iOS/iPadOS 27 (released 2026-09-14, S49). Label key: SOURCED S# = I opened that URL (see Sources); GUESS = my inference, not found in a source.

## Issues proven

1. iOS/iPadOS have no in-place caption overlay over another app. I found no public API for it, and Apple's own DTS engineer answered "There does not seem to be an accessibility control that can be used for such custom behavior in a third-party app" (Aug 2026) and called ReplayKit "the only option for this sort of thing on iOS" (Mar 2026). SOURCED S32, S33. Caveat: no Apple page states the negative outright; the sandbox page only says apps are isolated and reach out only through system services (S31). The conclusion rests on S31 + S32 + S33 + the absence of any API in the frameworks I read (S39-S47). SOURCED.
2. Android: a full-page, touch-through caption layer is blocked by the Android 12+ untrusted-touch rule. Touches passing through a FLAG_NOT_TOUCHABLE window reach the app beneath only if the window is same-UID, trusted (accessibility overlay, IME, assistant), invisible, alpha 0, or a single overlay with LayoutParams.alpha <= 0.8. TYPE_APPLICATION_OVERLAY is not trusted. The test uses the window's alpha value, not what it draws. SOURCED S5, S6.
3. Android 14+: user consent is needed for every capture session; the token is single-use; projection stops when the screen locks. An always-on, unattended reader is not possible. SOURCED S1, S2.
4. Google Play: AccessibilityService is policy-risky for a translator (the page says assistants, monitors, automation tools are not accessibility tools). MediaProjection needs a Console foreground-service declaration with a demo video. SOURCED S10, S11.
5. iOS capture is two different stacks. Before iOS 27: ReplayKit broadcast extension (community-reported 50 MB ceiling, no UI, PiP captures itself). iOS 27+: ScreenCaptureKit, 11 weeks old at time of writing, no field evidence. SOURCED S32, S37, S40, S41, S49. The 50 MB figure is community-only and from 2020; GUESS that it still holds.
6. Outside Play is not ungated: Android developer verification applies from 2026-09-30 in Brazil, Indonesia, Singapore, Thailand (certified devices, Android 8+, participating stores) and globally in 2027; unverified apps need ADB or the "advanced flow". SOURCED S25.
7. Copyright: Google Play's IP page lists "full unlicensed reproductions or translations of books outside the public domain" as a common violation and bans apps that induce or facilitate infringement; Apple 5.2.1/5.2.2/5.2.3 cover protected material, third-party content use and facilitating illegal sharing. SOURCED S12, S30.
8. Evidence gaps (not verified, see end): the App Review outcome for PiP-as-caption-surface, the real limits of iOS 27 background capture, Slide Over status on iPadOS 26/27.

## Android capability table

| # | Capability | What current docs say | Label |
|---|---|---|---|
| A1 | MediaProjection consent | Consent before each session. A session is one createVirtualDisplay call; each MediaProjection token usable once. On Android 14+, reusing the consent Intent or calling createVirtualDisplay twice throws SecurityException (for apps targeting 14+). | SOURCED S1, S2 |
| A2 | Single-app sharing | Android 14+: app screen sharing is on by default; user picks one app window or the whole display. The shared app only: status bar, nav bar, notifications and other system UI are excluded. Apps can opt out via createScreenCaptureIntent(MediaProjectionConfig.createConfigForDefaultDisplay()), but OEMs may override the opt-out. | SOURCED S1 |
| A3 | Status-bar indicator and auto-stop | Android 15 QPR1+: large status-bar chip for in-progress projection; tapping it stops sharing. Projection stops automatically when the screen is locked. onStop() fires for: user stop (app UI or chip), screen lock, another projection starting, app process killed. If no callback is registered, createVirtualDisplay throws IllegalStateException. | SOURCED S1, S2 |
| A4 | Foreground service | Type mediaProjection; permissions FOREGROUND_SERVICE + FOREGROUND_SERVICE_MEDIA_PROJECTION. Call createScreenCaptureIntent first, user must grant, then start the service, then getMediaProjection. Apps targeting 15+ cannot start it from a BOOT_COMPLETED receiver. Starting any FGS from background is blocked except listed cases (e.g. user taps a notification, bubble or widget; battery optimisation off; holds SAW, and for target 15+ must also have a visible overlay window). | SOURCED S3, S4 |
| A5 | Screen-off / app switch | Lock stops the projection (A3). With single-app sharing the API reports whether the captured content is visible (onCapturedContentVisibilityChanged) and size changes (onCapturedContentResize). What a user-visible app switch does to a single-app session in practice (frames from a hidden window) is not described. | callbacks SOURCED S1; practical behaviour GUESS |
| A6 | Overlay window | TYPE_APPLICATION_OVERLAY sits above activity windows, below status bar and IME; needs SYSTEM_ALERT_WINDOW; "The system may change the position, size, or visibility of these windows at anytime". User must grant the permission explicitly (Android 6+). Apps can call Window.setHideOverlayWindows(true) (Android 12+) to hide overlays over their window. | SOURCED S5, S7 |
| A7 | Touch pass-through rule | See Issue 2. Opacity = LayoutParams.alpha; max obscuring opacity 0.8 (readable via InputManager.getMaximumObscuringOpacityForTouch()); several overlay windows of one UID in the touch path combine as 1-(1-a1)(1-a2)... The check applies to touches "within the bounds of the window". Logcat: "Untrusted touch due to occlusion by PACKAGE_NAME". | SOURCED S5, S6 |
| A8 | What A7 means for a full-page caption layer | (a) One full-screen window, NOT_TOUCHABLE, alpha 1.0: scroll gestures are dropped. (b) Same window at alpha <= 0.8: touches pass, but caption text and plates are at most 80% opaque. (c) One small window per caption balloon: only gestures that start inside a balloon are affected, the rest of the page scrolls. | (a)(b) follow directly from S5 (SOURCED); (c) is GUESS, inferred from the "within the bounds" wording |
| A9 | Own overlay seen by full-display capture | A full-display projection would include our own caption windows (feedback). Single-app sharing avoids it because only the chosen app window is captured. | GUESS (A2 is sourced, the consequence is inferred) |
| A10 | Accessibility overlay | TYPE_ACCESSIBILITY_OVERLAY windows are trusted, so touch pass-through is allowed. AccessibilityService can attach a SurfaceControl overlay to a display or a window (API 34+), and takeScreenshot() exists (error codes for "secure content" and "too little time since last screenshot"). Manifest attribute canTakeScreenshot. A service that is not flagged isAccessibilityTool makes the system show a privacy notification "after a duration". On Android 16+, accessibilityDataSensitive also blocks dispatchGesture from non-tool services. | SOURCED S5, S6, S7, S8, S9. Exact screenshot interval and API-level annotations not read: GUESS |
| A11 | Google Play policy on AccessibilityService | Only services "designed to help people with disabilities" may declare isAccessibilityTool; the page lists assistants, monitoring apps, automation tools, launchers etc. as not accessibility tools. Non-tool apps need an in-app prominent disclosure with affirmative action (not only privacy policy), a Console declaration (targeting API 31+) with a video, and may not act autonomously. Violations can lead to app suspension or developer-account termination. | SOURCED S10. That a screen translator would be classed "not an accessibility tool" is GUESS (translation is not named either way) |
| A12 | Floating control bubble | Common approach is a small SYSTEM_ALERT_WINDOW window, non-focusable, draggable; OEMs (Xiaomi, OPPO, VIVO named) add overlay and background restrictions. The platform "Bubbles" API is for conversation notifications (conversation requirements, resizable embedded activity); Android 17 lets users bubble any app themselves from the launcher but that is a user action, not an app API. | SOURCED S23, S27, S61, S62 (S62 is a developer blog) |
| A13 | Background execution | Capture must live in the mediaProjection FGS (A4). Android 16: JobScheduler/WorkManager quotas now depend on standby bucket, top state, and whether a job runs alongside an FGS. Android 17: per-app memory limits based on device RAM; exit reason REASON_MEMORY_LIMITER; test with `am memory-limiter`. Battery-optimisation exemption lets an FGS start from background. | SOURCED S4, S18, S20. Effect on an on-device model process is GUESS |
| A14 | Tablets and foldables | Android 16 (target 36): orientation, resizability and aspect-ratio restrictions ignored at sw>=600dp (games exempt); Android 17: opt-out no longer available for target 37. New apps and updates on Play must target API 36 from 2026-08-31 (extension to 2026-11-01 offered). MediaProjection docs: use maximum WindowMetrics, make the app resizable, resize the capture on onCapturedContentResize. Foldable posture change can send one of several app instances to the background. Android 17 adds desktop interactive PiP (pinned layer, needs USE_PINNED_WINDOWING_LAYER) and a bubble windowing mode. | SOURCED S1, S14, S19, S21, S22, S24 |
| A15 | Changes in the two latest releases that touch this product | 15 QPR1: status chip + stop on lock. 15: FGS-from-background with SAW needs a visible overlay (target 15). 16: JobScheduler quotas; large-screen orientation override; accessibility gesture hardening. 17: memory limiter; bubbles for any app; no large-screen opt-out at target 37; setContentCaptureEnabled(false) no longer works for target 37 (apps must use FLAG_SECURE), so more apps may adopt FLAG_SECURE. | SOURCED S1, S4, S7, S18, S19, S21, S22. The FLAG_SECURE adoption effect is GUESS |
| A16 | FLAG_SECURE | Content is kept out of screenshots and non-secure displays; MediaProjection and accessibility screenshots return nothing or black for it. Play forbids facilitating or creating workarounds to bypass it (accessibility tools exempt only if they do not transmit, save or cache protected content off-device). | SOURCED S5, S8, S13, S61 |
| A17 | Model download after install (Play) | Play bans downloading executable code (dex, jar, .so) from outside Play; ML model weights are data. Play for On-device AI: AI packs install-time / fast-follow / on-demand, up to 1.5 GB per pack, 4 GB total per app version, models only for your own apps, downloads over 200 MB wait for Wi-Fi or explicit mobile-data consent, packs contain models only (no code). The doc's sample dependency is ai-delivery 0.1.1-alpha01. Play Asset Delivery has the same pack modes. Whether Play treats model files as "executable code" in review is not stated. | SOURCED S13, S16, S17; review treatment GUESS |
| A18 | Play AI-content policy | Applies to generative AI apps; exemptions named: summarisation-only apps, productivity features that improve an existing function. Translation is not mentioned. | SOURCED S15; applicability to MT GUESS |
| A19 | Direct APK / F-Droid | F-Droid: FLOSS only; binary dependencies built from source or from Debian; assets need valid licences; tracking libraries forbidden; no downloading executable binaries without consent. Google developer verification: see Issue 6; F-Droid has a documented open-source app registration route at Google. Whether F-Droid would accept a non-FLOSS model download is not stated. | SOURCED S25, S26; model acceptance GUESS |

## iOS and iPadOS capability table

| # | Route | Facts | Limits and App Review risk | Class |
|---|---|---|---|---|
| I1 | Draw over other apps | None found. Apps are sandboxed (S31). Apple DTS Aug 2026: ReplayKit cannot stream or exclude specific views; no accessibility control for such custom behaviour (S32). Community answer in an Apple forum thread: "For iOS, the answer is simply 'No.'" (S34). Two 2026 forum questions about overlays and capture have no Apple reply yet (S35, S36). | Do not design for it. | Not available |
| I2 | Share / Action extension | Receives items through NSExtensionContext inputItems (S52). The extension displays its view in the host app's context, terminates soon after finishing, cannot run long background tasks (S56, 2017 archive). | Memory: Apple publishes no number; React Native docs say 120 MB for Share extensions (S38, community doc). Extension content must relate to the app (2.5.16), no ads in extensions (2.5.18), disclose extensions in marketing text (4.4) (S30). Can show a translated image in its sheet; heavy models likely need handoff to the app (GUESS). | Solid |
| I3 | Safari Web Extension | iOS 15+; ships as an app extension; needs Apple Developer Program (S45). User grants per-website access (Ask / Allow / Deny) in the More menu or Settings; badge shown until granted (S45b). Guideline 4.4.2: must not interfere with Safari UI, "should not claim access to more websites than strictly necessary" (S30). | Works only in Safari. Replacing or overlaying page images in a content script is standard web-extension capability; cross-origin images and canvas limits, and extension memory, are untested here (GUESS). Pixels would go to the native app for OCR via native messaging (S45 lists the mechanism). Review risk moderate because of the piracy neighbourhood (GUESS). | Fragile |
| I4 | Shortcuts / App Intents on a screenshot | App Intents expose actions to Shortcuts, Siri, Spotlight, Action button, widgets, controls, Live Activities (S46). iOS 27: new Screenshot automation ("When a screenshot is saved"), more structured "Get What's On Screen", "Extract Text From Image" now reads tables/lists (S48). Shipping app EasyComix lists Action Button, Back Tap, AssistiveTouch, Siri as triggers plus "screenshot from any app" (S65, listing text). | Needs a user tap or automation per page; result shown as a snippet, notification, or by opening the app. Passing the screenshot into the intent as a parameter is plausible (App Intents has common file data types, S46) but untested here (GUESS). Low review risk. | Solid |
| I5 | ReplayKit broadcast upload extension | RPBroadcastSampleHandler receives video and audio CMSampleBuffers (S39). Started by the user through the system picker / Control Center (S32 describes RPSystemBroadcastPickerView). DTS Mar 2026: "Broadcast extensions were designed for ... broadcasting"; whether it stays alive across app switching: "Honestly, I'm not sure ... worth prototyping" (S33). | Community: 50 MB hard limit; larger frames on iPad push it over (S37, 2020). Extension has no overlay ability and cannot reach the screen except by handing results to another process (GUESS). Guideline 2.5.14: explicit consent and a clear visual or audible indication of recording (S30). | Fragile |
| I6 | iOS 27 ScreenCaptureKit | iOS/iPadOS 27.0+. "ScreenCaptureKit replaces ReplayKit for screen streaming and mirroring. A broadcast extension is no longer necessary." System picker (SCContentSharingPicker) lets the user pick the whole display or in-app content; background mode `screen-capture` keeps the stream alive for full-display capture; NSScreenCaptureUsageDescription required (S40, S41). The Persistent Content Capture entitlement is macOS 14.4+ and for VNC apps only (S42). DTS Aug 2026: selective include/exclude of windows via SCContentFilter is macOS-only, "currently not available on iOS" (S32). | Frames arrive in the main app (no 50 MB extension ceiling documented; memory budget of a backgrounded app is GUESS). Still no way to draw over another app. Minimum OS iOS 27, so older devices need I5. New, unproven in the field. | Fragile (new) |
| I7 | Picture in Picture as a caption surface | PiP is "playback of video in a floating, resizable window"; requires background audio configuration (S43). Video-call PiP (sample-buffer view) exists since iOS 15; its window "doesn't receive touch events" so no buttons (S44). ReplayKit captures the app's own PiP window, causing recursion, with no exclusion (S32). Shipping apps do use it: HoverLingo (translation of copied text in a PiP window, S67), Subtify (floating subtitles from other apps' audio, S68). | Review risk for non-video PiP: Apple 2.5.4 limits background services to intended purposes (S30); a developer asked in Sep 2026 whether custom PiP for non-video status is acceptable or Live Activities is intended, no answer (S36). Verdict GUESS: tolerable but fragile; possible rejection if audio background mode is declared without audio. | Fragile, rejection risk |
| I8 | Live Activity as a caption strip | Dynamic Island / Lock Screen / banner; payload 4 KB; up to 8 h active; "may truncate if height exceeds 160 points"; start while app is in foreground (or from a LiveActivityIntent); can update from background; text and images only (S47). | Shows one or two lines, never over the art. Review fit (Live Activities are meant for live events) not found in sources fetched: GUESS. | Fragile |
| I9 | In-app reader for CBZ, ZIP, PDF, image folders | Shipping examples import PDF/ZIP/images (Ichigo, S66), CBZ/PDF/photos (Comic AI Translator, S69), PDF/CBZ/photos/URL (EasyComix, S65). Translations render in place inside the page. | Guideline 4.2: must be more than "a collection of links" or repackaged website (S30). Download size disclosure for needed resources (4.2.3). Low technical risk; copyright rules in the next section. | Solid |
| I10 | iPad Split View, Slide Over, Stage Manager | iPadOS 26 introduced a new windowing system (resize, tile, Stage Manager, external display) (S57, 2025-06-09). The iPadOS 27 user guide lists windows, Stage Manager, "Move an app to an external display", and PiP multitasking (S50). UIKit scenes: each window is a scene with its own life cycle; dragging an image to a screen edge can open a new window (S51). | A translator window next to the reader stays visible, so it can render continuously. Capturing the neighbouring window and cropping the translator's own window out is a plausible design (iOS 27 picker offers whole display) but untested (GUESS). Whether Slide Over still exists in 26/27: not confirmed. | Solid for own window; capture part Fragile |
| I11 | Drag and drop of images between apps | Platform supports drag items with NSItemProvider (S51 sample). Which reader apps let users drag page images out is app-specific. | GUESS on coverage. Works as manual "page in, translated page out"; low review risk. | Solid, manual |
| I12 | External displays | iPadOS user guide documents moving an app to an external display (S50). Nothing found that lets an app draw on another app's window there. | GUESS: only an own-app caption window or mirror; no overlay. | Not an overlay path |
| I13 | Model downloads after install | App Store 2.5.2: no downloading or executing code that "introduces or changes features or functionality" (S30). Apple documents downloading and compiling Core ML models at runtime (S54). Background Assets: Apple-hosted or self-hosted asset packs, "only to download additional assets for your app" (S53). 4.2.3(ii): disclose download size and prompt before downloading resources needed on first launch (S30). Apple's Translation framework (iOS 17.4+) offers system on-device translation (S55). | Models as data are the documented pattern (SOURCED for Core ML); whether non-Core-ML weights run through a custom runtime are treated the same in review is GUESS. Pack size caps for Background Assets were not retrieved. | Solid if disclosed |
| I14 | Cloud use of page text or images | 5.1.2(i): "clearly disclose where personal data will be shared with third parties, including with third-party AI, and obtain explicit permission before doing so"; 5.1.1 consent and minimisation (S30). | Applies if any opt-in cloud translation is added. | Rule |

Solid / fragile / likely-rejection summary for iOS: Solid = I2, I4, I9, I11, I10 (own window). Fragile = I3, I5, I6, I7, I8, capture-of-neighbour on iPad. Likely rejection (GUESS, no review outcome found): PiP that declares background audio with no audio; anything marketed as overlay or "works over any app" that only works while a broadcast is running; any store text that links to or names reading sources.

## Shipping apps and what mechanism they use (Q7)

| App | Platform | Mechanism as documented | Label |
|---|---|---|---|
| Google Translate, Tap to Translate | Android | Copy text in any app, then tap the Translate bubble; works with text, not images; offers a floating icon on Pixel 6+; asks for "appear over other apps" | SOURCED S60 |
| overlay-translator (open source, GitHub) | Android | Capture via system screen sharing (MediaProjection), Shizuku, accessibility (Android 11+) or root; OCR on-device (ML Kit, PaddleOCR, manga OCR) or cloud; floating overlay needing Overlay permission; Android 14+ re-authorises each session; FLAG_SECURE screens capture black; OEM kills background | SOURCED S61 |
| Screen Translator (developer blog) | Android | MediaProjection, SYSTEM_ALERT_WINDOW bubble (non-focusable, selection overlay becomes focusable), ML Kit OCR and translation, CJK models | SOURCED S62 (developer's own account) |
| PlayTranslate (open source) | Android | One-tap or automatic screen translation; capture mechanism not stated; GPLv3, distributed as source on GitHub mirror, not Play | SOURCED S63 |
| Cosmo Screen Manga Translator | Android | Floating button captures the screen and translates; listing summary by a catalogue site, mechanism not stated | SOURCED S70 (third-party summary) |
| iTranscreen: Screen Translator | iPhone/iPad | "floating translations", "Shortcuts", "full-screen recognition"; mechanism not stated; iOS 18+, 253 MB | SOURCED S64 |
| EasyComix: Manga Translator | iPhone/iPad | PDF/CBZ/photo import, screenshot from any app, system-wide trigger (Action Button, Back Tap, AssistiveTouch, Siri), floating caption bar; OCR on device, only a few lines of text go to the developer's servers | SOURCED S65 (listing claims) |
| Manga Translator - Ichigo | iOS/iPadOS/macOS/visionOS | PDF, ZIP and image uploads; version notes mention a browser extension synced with the main app | SOURCED S66 |
| Comic AI Translator | iPhone | CBZ, PDF, photo import; toggle original/translated | SOURCED S69 |
| HoverLingo, Subtify | iPhone/iPad | PiP window showing translation of copied text (HoverLingo, iOS 17+) and floating subtitles from other apps' audio (Subtify, iOS 26.2+) | SOURCED S67, S68 |

Pattern: on Android the live overlay is built from MediaProjection (or accessibility) plus SYSTEM_ALERT_WINDOW; on iOS shipping apps combine file or screenshot import with an in-app reader and use PiP or Shortcuts for the floating or triggered parts. SOURCED S60-S70 for the apps; the pattern summary is GUESS.

## Store rules for copyrighted comics and model downloads (Q8)

- Google Play IP policy: no apps that infringe or "encourage or facilitate" infringement; "full unlicensed reproductions or translations of books outside the public domain" listed as common violation; listing text or screenshots that encourage unauthorised downloads count; you may need to prove rights; Google responds to DMCA notices. SOURCED S12.
- Apple: 5.2.1 no protected third-party material without permission; 5.2.2 content from a third-party service must be permitted by that service's terms, authorisation on request; 5.2.3 no facilitating illegal file sharing or saving media from third-party sources without authorisation. SOURCED S30.
- Consequences for the design (GUESS, my reading): keep "no built-in browser, no source list" as a hard rule; no save or export of translated pages; no bundled copyrighted samples; store text and screenshots must use own or licensed or public-domain art; a user-supplied-file reader is closest to what the stores already carry (S65, S66, S69 exist on the App Store).
- Capture-specific rules: Apple 2.5.14 explicit consent plus clear indication for any screen recording (S30). Play: no bypassing FLAG_SECURE (S13); FGS declaration with a video for mediaProjection (S11); AccessibilityService disclosure and declaration (S10).
- Model downloads: see A17, A19, I13. Android: Play AI packs or your own CDN (data, not code); Apple: runtime download is a documented Core ML pattern, disclose size (4.2.3(ii)).

## Recommended entry points per device, ranked

Ranking criterion: what to build and ship, trading reach against how solid the path is. If reliability matters more than the live-overlay promise, swap 1 and 2 on Android.

Android phone (Android 14-17):
1. MediaProjection (default consent dialog, prefer single-app sharing) + mediaProjection foreground service + small caption windows (one per balloon, A8c) + small control bubble (SYSTEM_ALERT_WINDOW). Closest to the Windows promise; Play-eligible with FGS declaration (A4, A11, S11). Per-session re-consent and stop-on-lock are part of the UX (A1, A3).
2. Open-file reader plus Share target for images/CBZ/PDF (no permissions, no consent prompts, Play-safe). The floor that always works. GUESS on exact share-target plumbing; no store barrier found.
3. AccessibilityService overlay + takeScreenshot as an optional mode for sideload/F-Droid builds only (trusted overlay allows full-layer pass-through, A10). Keep it out of the Play build unless Play clears the declaration (A11).

Android tablet and foldable:
1. Same as phone 1, using single-app sharing and onCapturedContentResize; recompute caption windows on resize and posture changes (A14).
2. Split-screen or freeform: reader app in one window, translator reader window in the other (multi-window is standard on sw>=600dp, S24); no overlay rules involved.
3. Open-file reader as above.

iPhone (iOS 18-27):
1. In-app reader for user files (CBZ, ZIP, PDF, image folders) via Files picker and Photos import (I9). Solid.
2. Screenshot -> Shortcut / App Intent / Share extension -> translated image back in a sheet or the app (I4, I2). Per-page tap; solid.
3. Safari Web Extension for pages the user reads in Safari (I3). Per-site grant; pixels handed to the app.
4. Experimental, iOS 27 only: ScreenCaptureKit full-display capture with a PiP or Live Activity caption strip (I6, I7, I8). Not in-place; label it beta. Pre-27: ReplayKit extension is not recommended (I5).

iPad (iPadOS 26-27):
1. In-app reader in a window beside the source app (Split View or Stage Manager), with drag and drop of page images into it (I10, I11, I9). Solid.
2. Same screenshot/Shortcut/share-extension routes as iPhone (I4, I2).
3. Safari Web Extension (I3).
4. Experimental: iOS 27 ScreenCaptureKit capture of the neighbouring window with the translator window showing the result (I6, I10). GUESS on cropping and memory.
External display: no overlay route (I12); treat as a bigger own window.

## Things a design must not promise

- "Works over any app on iPhone or iPad" or "captions drawn on the page" on iOS: no API (Issue 1). GUESS-free: S32, S33.
- "Touch-through full-page overlay on Android with fully opaque captions": blocked above alpha 0.8 (A7).
- "Always on", "unattended" or "survives screen lock/reboot" on Android: consent per session, stop on lock, no FGS start at boot for target 15+ (A1, A3, A4).
- "No prompts": Android shows the consent dialog and a status chip; iOS shows the system picker and recording indicator (A1, A3, I5, I6, S30 2.5.14).
- "Works in every reading app": FLAG_SECURE apps capture black (A16); apps may hide overlays with setHideOverlayWindows (A6); OEM skins kill overlays or background services (A12).
- "Same speed and quality as the Windows build": on-device model on phones is bounded by Android 17 memory limits and iOS extension limits (A13, I5; effect GUESS).
- "Fully offline from first launch": models are downloaded after install; Play requires Wi-Fi or consent above 200 MB (A17); Apple requires size disclosure and a prompt (4.2.3(ii), S30).
- "Nothing leaves your device" if any opt-in cloud mode exists: Apple 5.1.2(i) needs explicit disclosure and permission for third-party AI (S30).
- "Available on Google Play with accessibility mode": Play may refuse the AccessibilityService declaration for a translator (A11).
- "Install from anywhere with no checks": developer verification from 2026-09-30 (four countries) and 2027 (global) (Issue 6).
- Any wording that names reading sources, offers saving or exporting translated pages, or suggests getting free chapters (S12, S30).

## Sources

All opened by me on 2026-12-05 unless noted. Apple developer pages were read in their documentation-data form (.md) because the normal pages render with JavaScript; the text is Apple's.

Android and Google Play
- S1 https://developer.android.com/media/grow/media-projection (mentions Android 14, Android 15 QPR1; no date shown)
- S2 https://developer.android.com/about/versions/14/behavior-changes-14
- S3 https://developer.android.com/develop/background-work/services/fgs/service-types
- S4 https://developer.android.com/develop/background-work/services/fgs/restrictions-bg-start
- S5 https://developer.android.com/reference/android/view/WindowManager.LayoutParams (first 100,000 of 115,090 characters read; covers all quoted items)
- S6 https://developer.android.com/about/versions/12/behavior-changes-all
- S7 https://developer.android.com/privacy-and-security/risks/tapjacking
- S8 https://developer.android.com/reference/android/accessibilityservice/AccessibilityService (first 100,000 of 183,672 characters read)
- S9 https://developer.android.com/reference/android/accessibilityservice/AccessibilityServiceInfo
- S10 https://support.google.com/googleplay/android-developer/answer/10964491 (no last-updated date visible)
- S11 https://support.google.com/googleplay/android-developer/answer/13392821
- S12 https://support.google.com/googleplay/android-developer/answer/9888072
- S13 https://support.google.com/googleplay/android-developer/answer/9888379
- S14 https://support.google.com/googleplay/android-developer/answer/11926878
- S15 https://support.google.com/googleplay/android-developer/answer/14094294
- S16 https://developer.android.com/google/play/on-device-ai
- S17 https://developer.android.com/guide/playcore/asset-delivery
- S18 https://developer.android.com/about/versions/16/behavior-changes-all
- S19 https://developer.android.com/about/versions/16/behavior-changes-16
- S20 https://developer.android.com/about/versions/17/behavior-changes-all
- S21 https://developer.android.com/about/versions/17/behavior-changes-17
- S22 https://developer.android.com/about/versions/17/release-notes (betas listed through Beta 4.1, 2026-06-01; stable date is from S27)
- S23 https://developer.android.com/develop/ui/views/notifications/bubbles
- S24 https://developer.android.com/guide/topics/ui/multi-window
- S25 https://developer.android.com/developer-verification
- S26 https://f-droid.org/docs/Inclusion_Policy/
- S27 https://9to5google.com/2026/06/16/google-android-17-pixel-launch/ (dated 2026-06-16)

iOS and iPadOS
- S30 https://developer.apple.com/app-store/review/guidelines/ (no date shown; first 100,000 of 114,387 characters read, which covers 2.5, 4.2, 4.4, 5.1, 5.2.1-5.2.3)
- S31 https://support.apple.com/guide/security/runtime-process-security-sec15bfe098e/web (published 2024-12-19)
- S32 https://developer.apple.com/forums/thread/842905 (Apple DTS reply, Aug 2026)
- S33 https://developer.apple.com/forums/thread/818940 (Apple DTS reply, Mar 2026)
- S34 https://developer.apple.com/forums/thread/78360 (community, 2017-2022; one Apple DTS comment about macOS only)
- S35 https://developer.apple.com/forums/thread/852369 (Oct 2026, no replies)
- S36 https://developer.apple.com/forums/thread/846122 (Sep 2026, no replies)
- S37 https://developer.apple.com/forums/thread/651367 (Jun 2020, community only, source of the 50 MB figure)
- S38 https://reactnative.dev/docs/app-extensions (community doc, source of the 120 MB Share extension figure)
- S39 https://developer.apple.com/tutorials/data/documentation/replaykit/rpbroadcastsamplehandler.md
- S40 https://developer.apple.com/tutorials/data/documentation/screencapturekit.md
- S41 https://developer.apple.com/tutorials/data/documentation/screencapturekit/capturing-screen-content-on-ios.md
- S42 https://developer.apple.com/tutorials/data/documentation/bundleresources/entitlements/com.apple.developer.persistent-content-capture.md
- S43 https://developer.apple.com/tutorials/data/documentation/avkit/avpictureinpicturecontroller.md
- S44 https://developer.apple.com/tutorials/data/documentation/avkit/adopting-picture-in-picture-for-video-calls.md
- S45 https://developer.apple.com/tutorials/data/documentation/safariservices/safari-web-extensions.md
- S45b https://developer.apple.com/tutorials/data/documentation/safariservices/managing-safari-web-extension-permissions.md
- S46 https://developer.apple.com/tutorials/data/documentation/appintents.md
- S47 https://developer.apple.com/tutorials/data/documentation/activitykit/displaying-live-data-with-live-activities.md
- S48 https://support.apple.com/en-ae/149045 (published 2026-10-26)
- S49 https://www.macrumors.com/2026/09/14/apple-releases-ios-27/ (2026-09-14)
- S50 https://support.apple.com/guide/ipad/use-multitasking-on-ipad-ipad2c6d8de1/ipados (iPadOS 27 guide; only the contents list was read, not the multitasking articles)
- S51 https://developer.apple.com/tutorials/data/documentation/uikit/supporting-multiple-windows-on-ipad.md
- S52 https://developer.apple.com/tutorials/data/documentation/foundation/nsextensioncontext.md
- S53 https://developer.apple.com/tutorials/data/documentation/backgroundassets.md
- S54 https://developer.apple.com/tutorials/data/documentation/coreml/downloading-and-compiling-a-model-on-the-user-s-device.md
- S55 https://developer.apple.com/tutorials/data/documentation/translation.md
- S56 https://developer.apple.com/library/archive/documentation/General/Conceptual/ExtensibilityPG/ExtensionOverview.html (archive, updated 2017-10-19; may be outdated)
- S57 https://www.apple.com/newsroom/2025/06/ipados-26-introduces-powerful-new-features-that-push-ipad-even-further/ (2025-06-09)

Shipping apps
- S60 https://support.google.com/translate/answer/6350658
- S61 https://raw.githubusercontent.com/ciddwd/overlay-translator/master/README.en.md
- S62 https://dev.to/joe_wang_6a4a3e51566e8b52/how-i-built-a-floating-bubble-ocr-translator-for-android-lessons-learned-1k6o
- S63 https://sourceforge.net/projects/playtranslate.mirror/
- S64 https://apps.apple.com/us/app/id1663139919
- S65 https://apps.apple.com/app/id6759873531
- S66 https://apps.apple.com/app/id1641432177
- S67 https://apps.apple.com/us/app/-/id6754700490
- S68 https://apps.apple.com/sa/app/subtify/id6760586123
- S69 https://apps.apple.com/app/id6757125503
- S70 https://grand-screen.com/apps/cosmo-screen-manga-translator/ (third-party catalogue, not the Play page)

Not verified (left as GUESS above, or not claimed): Slide Over status on iPadOS 26/27; Safari image-replacement technique and cross-origin limits; App Review outcome for PiP-as-overlay and for Live Activity captions; iOS 27 background-capture duration and app memory budget; Background Assets pack size limits; AccessibilityService takeScreenshot minimum interval; SYSTEM_ALERT_WINDOW behaviour on Android Go; whether F-Droid or Play treat model weights as acceptable non-code assets; Android 17 QPR2 date. App Store and Play pages for the shipping apps are developer-written claims, not hands-on tests.
