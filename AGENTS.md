# SolidWorks AI Engineering Agent Rules

Bu çalışma alanında doğal dil ile gerçek bir yerel SolidWorks oturumunu kontrol etmek için `SolidWorksMcpServer.exe` (MCP Sunucusu + CLI) kullanılır.

## Temel İlkeler ve Birim Kuralları
1. **Gerçek SolidWorks Oturumu:** Tüm CAD işlemleri resmi SolidWorks COM/API (`SolidWorks.Interop.sldworks`) üzerinden gerçek SolidWorks oturumunda gerçekleştirilir. Python `win32com` betikleri kullanılmaz.
2. **Birim Sistemi (mm -> m):** Kullanıcıya sunulan ve araçlara verilen tüm uzunluk/boyut parametreleri **milimetre (`mm`)** ve açı parametreleri **derece (`deg`)** cinsindendir. Sunucu uzunlukları SolidWorks API'nin beklediği **metre (`m`)** birimine (`mm / 1000.0`) otomatik dönüştürür.
3. **Güvenlik:**
   - Mevcut CAD dosyalarının üzerine varsayılan olarak yazılmaz (`overwrite: false`).
   - Göreli dosya adları varsayılan olarak çalışma dizinindeki `output/` klasörüne kaydedilir.
4. **Araç Çağrısı:**
   - MCP araçları doğrudan `solidworks-mcp` üzerinden veya terminalde `.\bin\SolidWorksMcpServer.exe --cli-file <tool_name> <args.json>` (`--cli-b64` / `--cli <tool_name> '<json>'`) komutuyla çalıştırılabilir.
   - Detaylı modelleme, montaj, montaj ilişkileri (mate), çakışma testi ve doğrulama kuralları için `solidworks-autonomous-cad` skill'ini kullanın.
