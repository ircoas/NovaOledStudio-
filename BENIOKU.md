# Nova OLED Studio v1.0 (Topluluk Sürümü)

**SteelSeries Arctis Nova Pro (Wired & Wireless Base Station)** serisinin 128×64 monokrom OLED ekranı için sıfırdan geliştirilmiş, %100 Türkçe, yanma (burn-in) korumalı ekran özelleştirme ve stüdyo uygulaması.

---

## Öne Çıkan Özellikler

1. **Öncelik Sıralamalı Akıllı Medya Gösterici:**
   - **Soundpad**, **Spotify**, **YouTube Music** (hem masaüstü uygulaması hem tarayıcı sekmesi), **Apple Music** ve diğer medya oynatıcıları otomatik tanır.
   - Uygulamalar arasında **Öncelik Sıralaması** yapabilirsiniz (ör. Spotify çalarken Soundpad'den bir ses bastığınızda anında Soundpad efektini ekranda gösterir!).
2. **Gerçek Zamanlı Ses Visualizer (WASAPI Loopback):**
   - Ekstra sanal ses kartı veya sürücü kurmadan masaüstündeki ses ritmini gerçek zamanlı yakalar (16-Bant Tepe Noktalı Spektrum, Ayna Ses Dalgası, Osiloskop ve Hibrit Şarkı+Spektrum modları).
3. **Dahili 128×64 Piksel Çizim & Animasyon Stüdyosu:**
   - Uygulama içinden fareyle kendi logonuzu, yazınızı veya çok kareli animasyonunuzu çizin.
   - Tasarımlarınızı **`.novaoled`** uzantılı dosya olarak dışa aktarıp forumlarda diğer kullanıcılarla paylaşın!
4. **Hazır Animasyon Galerisi & GIF / Görsel Yükleyici:**
   - *Alfa Romeo 147 Cuore Sportivo*, *Retro Kaset Çalar*, *3B Yıldız Geçidi*, *Matrix Yağmuru*, *Siber Komuta HUD* ve *Minimal Gece Saati* hazır şablonları.
   - Bilgisayardan herhangi bir hareketli `.gif`, `.png`, `.jpg` yükleme ve Floyd-Steinberg Dithering desteği.
5. **Oyun & Donanım Monitörü + Otomatik Oyun Profilleri:**
   - CPU yükü, GPU yükü ve **GPU sıcaklığı (°C)**, RAM kullanımı ve canlı ağ indirme/yükleme hızı.
   - Belirlediğiniz oyunlar (örn. `cs2.exe`, `VALORANT`) açıldığında otomatik olarak Donanım Monitörüne geçme veya ekranı karartma.
6. **6 Katmanlı OLED Yanma (Burn-in) Koruması:**
   - Standart arayüzde sabit kalıp yanmaya yol açan üst durum çubuğu dahil tüm 128×64 pikseli kontrol eder.
   - Donanım parlaklık ayarı (`1–10`, varsayılan `2/10`), Piksel Gezdirme (`Orbit ±1..3 px`), PC Boşta Uyku, `Win+L` Kilit Karartma, Periyodik 30dk/5sn Piksel Dinlendirme ve Aşırı Beyaz Blok Yumuşatıcı.
   - Fiziksel GameDAC ses tekerleğini çevirdiğiniz an otomatik olarak kenara çekilip orijinal ses menüsüne yol verir.

---

## Güvenlik ve Şeffaflık Mimari Notu (VirusTotal & Antivirüs)

* **Sıfır İnternet Erişimi:** Uygulama içinde hiçbir ağ/internet soketi kodu bulunmaz.
* **Sıfır Çekirdek Sürücüsü:** Antivirüslerin riskli bulduğu `WinRing0.sys` vb. sürücüler kullanılmaz; yalnızca standart Windows `hid.dll`, `WASAPI` ve resmi ekran kartı kullanıcı arayüzleri kullanılır.
* **Yönetici İzni Gerektirmez:** Standart kullanıcı yetkisiyle (`asInvoker`) çalışır ve cihazın kalıcı yazılımına (Firmware / Flash) kesinlikle dokunmaz.
