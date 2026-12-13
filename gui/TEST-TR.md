# SteamPatch - arkadaş test paketi

1. ZIP'in tamamını yeni bir klasöre çıkar.
2. `Start-SteamPatch.cmd` dosyasını aç.
3. 1: kurulu oyununu seç, Steam mobil uygulamasıyla kendi QR girişini onayla. Oyun verisine yazılmaz. 2: izole, gerçek CDN eski->yeni manifest demosu (yaklaşık 51 MB ağ verisi).
4. Tarama sonunda STEAMPATCH_PLAN satırını paylaşabilirsin; QR kodunu, hesabına ait bilgileri veya ham giriş kayıtlarını paylaşma.

3. Yeni seçenek 3, en fazla 2 GiB büyüklüğündeki tamamlanmış public kurulu oyunun ayrı kopyasını oluşturur ve tek QR oturumunda kopyayı güncelleyip ACF teslimini doğrular. Başarısız kopya saklanır; Resume işlemi için Test-SteamPatch.ps1 -Action Resume -LabDirectory <kopya yolu> kullanılır.

**Bu paket mevcut Steam oyununu güncellemez.** Steam istemcisi entegrasyonu henüz kabul edilmedi. Oyunun tek kopyasında yazma denemesi yapma. Demo yalnızca kendi geçici klasörüne yazar; başarılı olursa temizler, başarısız olursa inceleme için korur. 65 MiB alan sınırı gerçek disk kotası değildir.

Lisans GPL-2.0; ilgili kaynak kodu paket içindeki source.zip dosyasındadır. SteamKit ve diğer bağımlılıklar NuGet üzerinden kaynak proje tarafından çözülür.

Seçenek 4: Steam kapalıyken gerçek kurulumun salt okunur ön kontrolü. Bu işlem güncelleme izni vermez ve oyun dosyalarına yazmaz.
