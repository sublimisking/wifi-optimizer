<img src="src/WifiOptimizer/Assets/icon.png" width="96" alt="">

# Wi-Fi Optimizer

Bizim evde bir modem ve ona kablosuz bağlı birkaç güçlendirici var. Hepsi listede güçlü görünüyor, ama biri oyunda takılıyor, öbüründe film donuyor. Hangisine bağlanacağımı bilmediğim için bu uygulamayı yaptım. Ağlara sırayla bağlanıp ölçüyor ve yapacağım işe göre en iyisinde kalıyor.

Windows 10 veya 11 ile [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) gerekiyor. Ağlar Windows'ta kayıtlıysa yeterli, uygulama Wi-Fi şifresi sormuyor.

```
dotnet publish src/WifiOptimizer -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:PublishReadyToRun=true -p:DebugType=none -o dist
```

## Ne yapıyor

**Yalnız ölç** ağları gezer; ping, dalgalanma, paket kaybı, indirme ve yüklemeyi ölçer, sonra oyun, oyun indirme, film ya da genel kullanım için en iyisine bağlanır. Üstteki çizgi yolun hangi parçasının yavaş olduğunu gösterir: bilgisayar, varsa aradaki cihaz (güçlendirici ya da ikinci modem), modem, internet.

**Optimize et** bunlara ek olarak Wi-Fi kartının birkaç ayarını tek tek dener. İki ölçümde de işe yarayan ayar kalır, yaramayan geri alınır. Eski ayarlara tek düğmeyle dönülür.

Bilgisayarda arkada bir indirme varsa ölçümden önce durup haber verir.

## Neden böyle

İlk sürümün bütün ölçümleri çöpe gitti. Uygulama evdeki her ağa "kötü" dedi, ben de suçu modemde aradım. Sonradan Steam'in o sırada 8-47 Mbit/s hızla oyun indirdiğini gördüm. Şimdi ölçüm, bilgisayarın kendi trafiğine bakmadan başlamıyor.

- Listedeki sinyal gücü yalnız bilgisayarla ağ arasını anlatıyor. Güçlendiricinin modeme nasıl bağlandığı ancak bağlanıp ölçünce belli oluyor.
- Güçlendiricim kendi ağını kurup kendini modem gibi tanıtıyor. Ona atılan ping 3 ms çıkıyor ve her şey iyi sanılıyor. Uygulama yolu adım adım izleyip arkadaki asıl modemi buluyor.
- Hız testi dosya boyutuyla değil süreyle bitiyor. Zayıf ağda 200 KB'lık yükleme 20 saniyede tamamlanmamıştı.
- `netsh` çıktısını okumaktan vazgeçtim, metni Windows'un diline göre değişiyor. Hazır Wi-Fi kütüphanesi yerine Windows arayüzünü doğrudan çağırıyorum, çünkü kalabalık bilgisi ağın ham yayınında duruyor.
- Python ile başlamayı düşündüm, C#'a döndüm. Windows arayüzüne doğrudan erişiyor ve kodu kendim de düzeltebiliyorum.

## Eksikleri

- Arkada indirme yokken uzun süreli bir ölçüm serim henüz yok. İyi, orta ve kötü sınırları bu yüzden başlangıç değeri.
- Kart ayarları yalnız MediaTek sürücülerinin adlarıyla tanınıyor. Başka kartta denenecek ayar bulunmaz. Ayar denemesinin tamamı gerçek kartta daha koşulmadı, testleri sahte kartla yapıldı.
- Ping 1.1.1.1 adresine ölçülüyor, oyunun içinde görünen ping bu değil.
- Aynı adlı 2,4 ve 5 GHz yayınlarında Windows bazen istenen yayına geçmiyor. O yayın "ölçülemedi" diye görünüyor.
- Ölçerken internet kısa süre kesiliyor. Hızlı hatta ağ başına yüzlerce MB harcanabilir.

## Gizlilik ve yetki

Ayarlar, geçmiş ve günlük `%LOCALAPPDATA%\WifiOptimizer` klasöründe kalıyor. Dışarıya ping ve Cloudflare hız testi trafiği gidiyor, ağ adı gitmiyor. Modem adresi, şifre ya da başka bir ev bilgisi kodda yok.

Uygulama normal yetkiyle çalışır. Yalnız kart ayarı değişirken Windows izin ister ve ayrı bir yardımcı açılır. Bu yardımcı dört ayar adı ve tek haneli değer dışında bir şey kabul etmiyor. Eski ayarlar değişiklikten önce diske yazılır, yazılamazsa kart ayarına dokunulmaz. Yardımcı aynı exe olduğu için exe'yi başkasının değiştirebileceği bir klasöre koyma.

## Yapay zekâ

Kodu ve testleri Claude Code ile yazdım. Ne ölçüleceğine, işlerin ayrı notlanmasına ve ekrana ben karar verdim. Ajanın uyduğu kurallar [AGENTS.md](AGENTS.md) dosyasında. Yayından önce kodu başka bir model (GPT-6.3 Astra) üç tur denetledi, üçünde de reddetti. En ciddi bulgusu, optimize yarıda kesilince bilgisayarın başladığı ağa dönmemesiydi. Yamalar yetmeyince geri dönüşün tamamını tek bir sınıfa (`NetworkSession`) topladım. Son turda güvenlik ve geri dönüş açığı kalmamıştı, ekrandaki beş yanıltıcı bilgiyi düzelttim. O son düzeltmeler yeniden denetlenmedi. Testler yeşilken gerçek ağdaki ilk deneme, hız testinin hiç bağlanamadığını ve bunu 0 diye gösterdiğini ortaya çıkardı. O günden beri ölçüm kodu değişince gerçek ağda da deniyorum.

## Lisans

MIT, [LICENSE](LICENSE).
