# MARSA Lab — Arsitektur Relay Standalone

Status: rancangan implementasi pada branch `feature/standalone-relay`.

## Tujuan

Laptop Client dan Admin/Guru Android harus dapat berkomunikasi melalui `https://relay.marsa9.com` tanpa bergantung pada komputer Guru di laboratorium. Gateway menjadi pusat komunikasi dan state untuk Client.

Produksi tetap memakai Gateway lama sampai seluruh tahap implementasi dan pengujian lulus.

## Temuan kode saat ini

- `MarsaLab.RemoteClient` sudah mengirim heartbeat, mengambil antrean perintah, mengirim hasil, dan mengirim screenshot ke URL Gateway.
- `MarsaLab.Gateway` saat ini meneruskan endpoint `/c/{lab}/api/...` ke objek `Agent` dari koneksi `/agent/ws`. Inilah ketergantungan pada aplikasi Guru di lab.
- Admin Android pada repository `tamamul/marsalab-android` sudah menggunakan kontrak Gateway: `/auth/login`, `/auth/labs`, dan `/l/{lab}/api/...`.
- Karena kontrak Admin Android tersebut sudah sesuai, target awal adalah mempertahankan API dan tidak mengubah aplikasi Android.

## Arsitektur target

1. Remote Client membuat koneksi keluar HTTPS ke `/c/{lab}/api/...`.
2. Gateway memvalidasi ClientToken, memperbarui status Client, menyimpan antrean perintah, dan menerima screenshot.
3. Admin Android login langsung ke Gateway menggunakan akun Admin yang sudah ada.
4. Admin Android menggunakan endpoint `/l/{lab}/api/...` yang sama seperti sekarang. Gateway melayani data dan kontrol dari state lokal, bukan meneruskan ke Guru.
5. Komputer Guru dan `/agent/ws` tetap boleh digunakan untuk kompatibilitas lama, tetapi tidak menjadi syarat jalur standalone.

## Kontrak API yang dipertahankan

### Client ke Gateway

- `POST /c/{lab}/api/heartbeat`
- `GET /c/{lab}/api/commands/next?clientId=...`
- `POST /c/{lab}/api/commands/{id}/result`
- `POST /c/{lab}/api/screens/{clientId}?w=...&h=...&m=...`

Autentikasi: `X-Marsa-Token` atau Bearer dengan ClientToken khusus lab.

### Admin Android ke Gateway

- `POST /auth/login`
- `GET /auth/labs`
- `GET /l/{lab}/api/clients`
- `GET /l/{lab}/api/summary`
- `POST /l/{lab}/api/commands`
- `POST /l/{lab}/api/watch`
- `GET /l/{lab}/api/screens`
- `GET /l/{lab}/api/screens/{clientId}`
- `POST /l/{lab}/api/control/{clientId}`
- `GET /l/{lab}/api/commands/recent`

Autentikasi: sesi Admin Gateway yang sudah ada. Peran viewer/controller tetap ditegakkan di Gateway.

## Komponen state di Gateway

- Registrasi Client per lab: ID, nama komputer, alamat IP, last-seen, status online.
- Antrean perintah: target Client, jenis perintah yang diizinkan, status, hasil, waktu dibuat.
- Watch state: mode thumbnail/full dan masa berlaku.
- Screenshot terbaru: cache sementara per Client dengan batas ukuran dan TTL.
- Antrean input remote: event mouse/keyboard dengan batas jumlah dan validasi.
- Audit: catatan tindakan Admin.

Data registrasi dan riwayat perintah disimpan secara atomik di direktori data Gateway agar tidak hilang saat service restart. Screenshot dan antrean input bersifat sementara dan dibersihkan berdasarkan TTL.

## Keamanan dan batasan

- Jangan pernah mencampur Admin token/session dengan ClientToken.
- Jangan menyediakan endpoint eksekusi shell arbitrer.
- Pertahankan allowlist perintah yang sudah ada.
- Batasi ukuran screenshot, jumlah event input, antrean perintah, dan masa berlaku watch.
- Client hanya boleh membaca antrean miliknya sendiri dan mengirim hasil untuk perintah yang memang ditujukan kepadanya.
- Lab dianggap online berdasarkan heartbeat Client yang masih segar, bukan hanya koneksi Guru.
- Jangan menyimpan screenshot secara permanen.
- Jangan mengubah konfigurasi atau binary Gateway produksi selama pengembangan.

## Tahapan implementasi

1. Implementasi store dan API Client standalone di Gateway.
2. Implementasi jalur Admin `/l/{lab}/api` yang membaca/menulis store standalone, dengan fallback legacy agent bila dibutuhkan.
3. Perbarui status `/auth/labs` agar online berdasarkan Client aktif.
4. Build Gateway Linux dan Windows apps melalui GitHub Actions.
5. Uji API Client dan Admin secara otomatis, termasuk token salah, viewer/controller, TTL offline, antrean perintah, screenshot, dan input.
6. Uji Admin Android existing terhadap Gateway standalone tanpa mengubah APK.
7. Baru setelah seluruh tes lulus, siapkan deployment terpisah dengan backup dan rollback.

## Prinsip kompatibilitas

- Jangan menghapus atau merombak jalur lama `/agent/ws` dan `/l/{lab}/api`.
- Jangan mengubah project Admin, Client lama, atau Android tanpa kebutuhan yang dibuktikan oleh pengujian.
- Semua perubahan dikembangkan di branch ini; `main` dan server produksi tetap stabil.
