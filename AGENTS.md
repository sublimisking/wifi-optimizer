# Wi-Fi Optimizer

Evdeki Wi-Fi ağlarını tek tek ölçüp seçilen işe göre en iyisine bağlanan Windows uygulaması. C#, .NET 10, WPF.

- `src/WifiOptimizer.Core`: ölçüm, puan, tavsiye, test sırası. Windows'a bağlı kod girmez.
- `src/WifiOptimizer`: Windows Wi-Fi ve ping çağrıları (`Native/`), pencere, kayıt.
- `tests/WifiOptimizer.Tests`: çekirdeğin testleri, yerel sahte sunucuyla.

Test: `dotnet test tests/WifiOptimizer.Tests`
Exe: `dotnet publish src/WifiOptimizer -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:PublishReadyToRun=true -p:DebugType=none -o dist`

## Kurallar
- Wi-Fi şifresi okunmaz, sorulmaz, yazılmaz. Yalnız Windows'ta kayıtlı profillerle bağlanılır.
- Gerçek ağ adı, modem adresi ya da şifre repoya girmez, testlerde uydurma adlar kullanılır.
- Yönetici yardımcısı (`CardSettings`) yalnız `Known` listesindeki ayarları yazar. Listeye serbest metin alan ayar eklenmez.
- Bilgisayarda indirme varken alınan ölçümle ayar tutulmaz, teşhis yazılmaz.
- Başlangıç ağı ve değişen kart ayarları yalnız `NetworkSession` içinde tutulur ve orada geri alınır. Pencere geri dönüş kararı vermez, sonucu gösterir.
- Her hata ve iptal yolu başlangıca döner. Bu davranışın testleri silinmez.
- Ölçülemeyen değer `null` kalır, 0 gösterilmez.
- `netsh` çıktısı okunmaz, dili Windows'a göre değişir.
- Ölçüm ve bağlantı kodu değişince gerçek ağda da dene. İlk sürümün hataları testlerde görünmedi.
- Arayüz Türkçe, kod ve yorumlar İngilizce.
