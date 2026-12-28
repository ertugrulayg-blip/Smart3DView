# Smart3DView — Autodesk App Store (Design and Make Marketplace) form metinleri

Form: Desktop-based App · Win64 · English. Dosyalar:
- App File: `out\Smart3DView-<sürüm>-store.zip` — şu an `out\Smart3DView-1.25.3-store.zip` (2026-10-30: "Export GLB" mağazada da var; mağaza derlemesi `-p:Store=true` = aktarımdan sonra tarayıcı kendiliğinden açılmaz, "View in browser" düğmesi) (`tools\make-bundle.ps1` üretir; `out\Smart3DView-<sürüm>.zip` site indirmesidir, mağazaya YÜKLEME; Smart3DView.bundle + PackageContents.xml + Smart3DView-Help.html)
- App Icon: `store\icon-120.png` (büyük kopya `store\icon-512.png`)
- Command icons: Smart 3D View → `store/ribbon-32.png`; Export GLB → `store/ribbon-glb-32.png` (16 px ve 128 px kopyaları da var; ribbon çiziminden, `Icons.Globe`)
- Screenshots: gerçek Revit modelinden alınacak (her biri ≤ 2 MB, png/jpg)

---

## App Name (≤ 50)
Smart3DView - Fast 3D Section Box Viewer

> YALNIZ ASCII! Autodesk ad metninden kurulum klasörü adı üretiyor. 2026-11-17: uzun tire (–) bazı makinelerde `?` oldu → "Error 1324 ... contains an invalid character" (kullanıcı yorumu). Ad değişince mağaza kurulumu yeniden üretilir.

## App Short Description (≤ 200)
Open any part of your Revit model in its own fast 3D window: detailed colors, pencil-sketch and grayscale tones, color by model, clash detection, 3D measuring, live section box editing and pictures.

## App Description (≤ 4000)
Smart3DView opens the area you are working on in a separate, GPU-accelerated 3D window that you can keep on a second screen while you model. It is built to make 3D easy to read: no materials, no clutter, just clean tones, crisp edges and solid poché where the section box cuts.

**Open exactly what you need**
- Select elements → the area around them opens (with a small margin).
- In a 3D view with an active section box → that box opens.
- In a plan view → drag a rectangle; the height comes from the view range.
- Linked models are included; elements you hide in a 3D view stay hidden.

**Detailed color mode**
Every element type in its own color, so equipment is easy to tell apart: walls gray, doors near white, cable trays metallic, ducts galvanized, mechanical equipment violet, electrical equipment amber, lighting yellow — and pipes and ducts in their system colors.

**Tones made for reading 3D**
White, Light gray, Gray, Dark and Paper — a hand-drawn pencil sketch on an ice-white background with every element and every cut face outlined — switch with one click or keys 1–7.

**Colored by model**
The host model and every linked model get their own pastel color, with a legend next to the model list — see at a glance which file an element comes from.

**Large areas without waiting**
Big section boxes are read in slices with a progress bar; press Esc to cancel at any time.

**Clash detection between services**
One click highlights touching or overlapping elements of different services in two colors — one side red, the other blue — so you can see at a glance which is which: cooling vs. ducts, ducts vs. fire protection, cable trays vs. mechanical, MEP vs. beams and columns. Parts of the same run (a pipe and its own elbow or coupling), elements connected through connectors and a pipe with its own insulation are not reported. Click a clashing element to see what it clashes with. Hidden categories are skipped. Works across linked models.

**3D measuring with snapping**
Measure point to point in 3D. The cursor snaps to corners, edge midpoints, edges and pipe/duct centerlines, with AutoCAD-style markers (X, circle, parallel lines). Lock the measurement to the X, Y or Z axis; results use the project's length units.

**Models list and Show in Revit**
The host file and every linked model are listed at the top left — click a name to hide or show that whole model. Select an element and click Show in Revit to select and zoom to it in Revit.

**View cube, live tags, reload and multiple windows**
A view cube in the corner gives exact top, front, side and corner views. Tag mode shows the category and type of the element under the cursor. Reload (R / F5) brings in changes made in Revit while keeping the camera, box, tone and clash results. Each click on the ribbon button opens a new window, so you can keep several 3D areas open at once.

**Live section box**
Drag the face handles to shrink or grow the box, or move the whole box along an axis. Cutting happens on the graphics card, so changes are instant. Growing the box reads only the newly included elements from Revit. Cable trays are shown at Fine detail.

**Export GLB**
Save the whole model (with the linked models you choose, from the ribbon button) or just what is open in the 3D window as a .glb (glTF) file — a standard 3D format that opens in any glTF viewer. To export only a specific area, open it with Smart3DView (adjust the box if needed) and click Export GLB in the 3D window. The file stays on your computer. Optionally click View in browser to open it in Smart3DView Web, our free browser viewer: it runs locally in your browser and never uploads the file.

**Take picture**
Saves a high-resolution image (about 4K) of the current view into your model under Project Browser → Renderings, ready to place on sheets, and as a PNG file. A small window shows the picture and opens the file or its folder.

**Fast on any graphics card**
Geometry is uploaded to the GPU once; navigation stays smooth even on integrated graphics thanks to adaptive resolution while you orbit.

**Navigation like Revit**
Shift + middle mouse to orbit (around the selected element), middle mouse to pan, wheel to zoom towards the cursor, double-click or F to fit.

**Trial and license**
Every feature is available for 14 days. After the trial, grayscale 3D viewing remains free forever. A one-time full license (USD 4, two computers, no subscription) unlocks Colored and Detailed modes, Clash detection, 3D measuring, Take picture, Export GLB and Box editing.

## Publisher Privacy Policy
https://schema-tools.net/privacy-policy.html

## App Version
- Version Number: 1.25.3
- Version Description: 1.25.3: Installer fix - removed a special character from the app name that caused "Error 1324" on some systems. Supports Revit 2025, 2026 and 2027. New in 1.25: Export GLB (whole model with chosen links, or the current 3D window, to a standard .glb/glTF file); a small hint next to the cursor when no area is selected (instead of a dialog); every window uses the Smart3DView icon; F1 opens the Smart3DView help in every window. Earlier: Paper tone is now a hand-drawn pencil sketch (all edges and cut faces outlined); Colored mode gives each model its own pastel color with a legend; large section boxes are read in slices with progress and Esc to cancel; Box, Measure and Clash options open as floating strips above the toolbar; the Black tone was removed. Also includes Detailed color mode, clash tolerance, reload (R / F5), multiple windows, 3D measuring with snapping and X/Y/Z lock, model visibility list, Show in Revit, view cube and live tags.

## Commands (Add Commands)
- Command: **Smart 3D View** — Ribbon: Add-Ins tab → Smart3DView panel.
  Description: Opens the selected elements, the active 3D section box, or an area dragged in a plan view in the Smart3DView 3D window. Press F1 on the button for help.
- Command: **Export GLB** — Ribbon: Add-Ins tab → Smart3DView panel.
  Description: Exports the whole model, with the linked models you choose, to a single .glb (glTF) file on your computer; open it in any glTF viewer or in Smart3DView Web. Esc cancels. Press F1 on the button for help.

## General Usage Instructions
1. In Revit open the Add-Ins tab and click Smart 3D View in the Smart3DView panel.
2. What opens depends on the context: the selected elements (plus a small margin), the section box of the active 3D view, or — in a plan view — a rectangle you drag (height from the view range).
3. Navigate: Shift + middle mouse to orbit, middle mouse to pan, wheel to zoom, double-click or F to fit. Left click selects an element and shows its category, type and ID.
4. Choose a tone at the bottom right (keys 1–7). Detailed (default) gives every element type its own color; Colored gives the host model and each linked model its own pastel color; Paper draws a pencil sketch.
5. Box (B): drag the blue handles to move faces; Move (M) or Ctrl + drag slides the whole box. Areas beyond the loaded region are read from Revit when you release the mouse.
6. Clash (C): elements clashing with a different service turn red and blue; click one to see its partner.
7. Measure (D): click two points; the cursor snaps to corners, midpoints and edges. X / Y / Z lock the axis, Free releases it, Delete clears all measurements.
8. Models (top left): click the host or a linked model to hide or show it. Show in Revit selects the clicked element in Revit. Tag (T) shows category and type on hover; the view cube at the top right sets exact views.
9. Reload (R / F5) reads changes from Revit and keeps your view. Clicking Smart 3D View again opens another window.
10. Take picture (P): the view is saved into the model under Project Browser → Renderings.
11. Export GLB: the Export GLB button on the ribbon saves the whole model (pick the linked models to include); the button in the 3D window saves what is open there. When it finishes, Open folder shows the file and View in browser opens it in Smart3DView Web.
12. Help: F1 or the ? button. The license window opens from the Trial / Free version button.

## Installation/Uninstallation
The installer copies Smart3DView to the ApplicationPlugins folder (%APPDATA%\Autodesk\ApplicationPlugins\Smart3DView.bundle). Restart Revit after installing; the Smart3DView panel appears on the Add-Ins tab. No other setup is needed — the 14-day trial starts on first use.
To uninstall, close Revit and remove Smart3DView in Windows Settings → Apps → Installed apps (or Control Panel → Programs and Features). Settings and license information in %LOCALAPPDATA%\Smart3DView can be deleted afterwards.

## Support Information
Support: schematoolssupp@outlook.com or https://schema-tools.net/contact.html. We usually reply within two business days (Monday–Friday, CET/TRT). Please include your Revit version, the Smart3DView version (shown in the window title) and, if possible, a screenshot. Help: https://schema-tools.net/smart3dview/help/

## Additional Information
- Compatible with Revit 2025, 2026 and 2027 (Windows 64-bit). The compatibility list in the submission form only offers versions up to 2016, so 2016 was selected only to place the app in the Revit store; the package (PackageContents.xml) targets R2025, R2026 and R2027.
- Requires a graphics card with OpenGL 3.3 (any GPU from the last decade, including integrated graphics).
- User interface in English and Turkish (follows the Windows language).
- Privacy: everything runs on your computer; the model is never uploaded. License activation and an approximately weekly check contact Polar (api.polar.sh) with the license key and an anonymous device code only. Export GLB writes the file to your computer only; View in browser hands it to the Smart3DView Web page through a local connection on your computer, without uploading it.
- Pictures are also kept as PNG files in %LOCALAPPDATA%\Smart3DView\images.
- Quick start and help: https://schema-tools.net/smart3dview/help/

## Known Issues
- Requires OpenGL 3.3; in some remote desktop sessions or virtual machines without a graphics driver the 3D window cannot start (a message is shown).
- Opening a very large area can take several seconds while geometry is read from Revit; navigation is fast once it is open.

## Learn More Url
https://schema-tools.net/smart3dview/

## Ekran görüntüleri (gerçek Revit modelinden, ≤ 2 MB)
1. Gri tonlarda bir bina bölümü (Açık gri ya da Beyaz), kesit poşesi görünür.
2. Renkli mod: ana model ve bağlı modeller ayrı pastel renklerde, sol üstte açıklama; ya da Kağıt (kalem eskizi).
3. Çakışma: kırmızı/mavi elemanlar + alt çubukta "clashes with …" yazısı.
3b. Ölçü: yakalama işaretiyle bir 3B ölçü; yan panelde disiplin filtresi açık.
4. Kutu düzenleme: mavi tutamaçlar görünür.
5. Revit Proje Tarayıcısı → Renderings altında kaydedilmiş Smart3DView görüntüsü.
6. (İsteğe bağlı) Koyu ya da Kağıt tonu.
