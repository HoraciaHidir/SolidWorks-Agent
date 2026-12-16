🇬🇧 [English](README.md) | 🇹🇷 **Türkçe**

# SolidWorks Autonomous CAD Agent (`solidworks-mcp` — `V1.0001`)

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6?logo=windows&logoColor=white)](https://github.com/HoraciaHidir/SolidWorks-Agent)
[![Runtime](https://img.shields.io/badge/.NET%20Framework-4.8-512BD4?logo=dotnet&logoColor=white)](SolidWorksMcpServer.csproj)
[![MCP Tools](https://img.shields.io/badge/MCP%20Tools-45-success)](#4-desteklenen-45-mcp-aracı-v10001)

Doğal dil komutlarıyla gerçek bir yerel **SOLIDWORKS** oturumunu resmi SolidWorks COM/API (`SolidWorks.Interop.sldworks`) üzerinden kontrol eden, sıfır harici bağımlılıklı C# tabanlı **Model Context Protocol (MCP) Sunucusu, CLI ve Antigravity CAD Skill Paketi**.

---

## 1. Mimari

```mermaid
flowchart LR
    Client["AI İstemcisi (Claude Desktop / Claude Code / Cursor / Antigravity)"] <-->|"JSON-RPC 2.0 (stdio)"| Server["SolidWorksMcpServer.exe (.NET 4.8)"]
    Server <-->|"COM Interop (ROT)"| SW["SOLIDWORKS Masaüstü (SLDWORKS.exe)"]
    Server --> HUD["Canlı CAD HUD Arayüzü"]
```

- **Dil ve Çalışma Zamanı:** 64-bit C# (`.NET Framework 4.8`, `csc.exe`) — harici ücretli API veya Python `win32com` bağımlılığı yoktur.
- **CAD Entegrasyonu:** Resmi SolidWorks .NET Interop üzerinden doğrudan yerel `SLDWORKS.exe` COM sunucusuna (`SldWorks.Application`) bağlanır.
- **Çift Çalışma Modu:**
  1. **MCP Stdio Sunucu Modu (`--mcp --v4`):** Claude Desktop, Claude Code, Cursor veya Antigravity tarafından stdio üzerinden başlatılır; asenkron `notifications/cancelled` iptal destekli JSON-RPC 2.0 protokolüyle çalışır ve canlı CAD HUD arayüzünü açar.
  2. **CLI Modu (`--cli`, `--cli-file`, `--cli-b64`):** Terminalden tekil araç çağrısı yapmak veya test çalıştırmak için kullanılır (`--cli-file` ve `--cli-b64` Windows PowerShell JSON tırnak sorunlarını önler).
- **Birim Sistemi:** Kullanıcıya açık tüm uzunluk parametreleri **milimetre (`mm`)**, açı parametreleri **derece (`deg`)** cinsindendir. Sunucu uzunlukları SolidWorks API'nin beklediği **metre (`m`)** birimine (`mm / 1000.0`) otomatik dönüştürür.
- **Dilden Bağımsız Seçim:** Türkçe (`Ön Düzlem`, `Üst Düzlem`, `Sağ Düzlem`) ve İngilizce (`Front`, `Top`, `Right`) SolidWorks kurulumlarıyla uyumludur.

---

## 2. Hızlı Kurulum (Tek Tık / 2 Adım)

### Gereksinimler
- **Windows 10 / 11 (x64)**
- Kurulu bir yerel **SOLIDWORKS** masaüstü uygulaması (COM kaydı etkin)
- **.NET Framework 4.8** (Windows ile hazır gelir — ek SDK kurulumu gerekmez)
- Herhangi bir MCP destekli AI istemcisi (**Claude Desktop**, **Claude Code**, **Cursor** veya **Antigravity**)

### Kurulum
Bu repo telif/lisans temizliği için hazır `.exe` veya SolidWorks `.dll` dosyası **içermez**. Kurulum betiği bilgisayarınızdaki kendi SOLIDWORKS kurulumundan (`api\redist\`) Interop DLL'lerini otomatik olarak alır ve Windows'taki `.NET Framework 4.8` (`csc.exe`) ile sunucuyu 2 saniyede yerel olarak derler.

**Yöntem A — ZIP ile indirirseniz (En Kolay):**
1. GitHub'da **Code > Download ZIP** ile indirin ve klasöre çıkarın.
2. Klasörün içindeki **`KURULUM.bat`** dosyasına çift tıklayın.

**Yöntem B — Git ile klonlarsanız:**
1. Repoyu bilgisayarınıza klonlayın:
   ```powershell
   git clone https://github.com/HoraciaHidir/SolidWorks-Agent.git
   cd SolidWorks-Agent
   ```
2. Kurulum betiğini çalıştırın:
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\install.ps1
   ```
   *(Dosyaları `%LOCALAPPDATA%\SolidWorks-Agent` yerine mevcut klasörde tutmak için `-UseCurrentFolder`, SolidWorks özel bir dizine kuruluysa `-SolidWorksPath "D:\..."` parametresi kullanabilirsiniz.)*

### Kurulum Ne Yapar?
1. Yerel SolidWorks kurulumunuzu bulur ve `SolidWorks.Interop.*.dll` dosyalarını kendi bilgisayarınızdan kopyalar.
2. `SolidWorksMcpServer.exe`'yi sizin SolidWorks sürümünüzle %100 uyumlu olacak şekilde otomatik derler.
3. `solidworks-autonomous-cad` skill'ini (`SKILL.md` + `standards.json`) `%USERPROFILE%\.gemini\config\skills\solidworks-autonomous-cad\` altına kurar.
4. `solidworks-mcp` sunucusunu `%USERPROFILE%\.gemini\config\mcp_config.json` dosyasına mevcut diğer MCP ayarlarınızı bozmadan ekler.
5. `SolidWorksMcpServer.exe --cli detect_solidworks` ile doğrulama yapar.

Kurulum bitince istemcinizi yeniden başlatın, SolidWorks'ü açın ve şu komutu deneyin:
> *"SolidWorks'te yeni bir Parça belgesi aç, Ön Düzlem'de 50 x 50 mm merkez dikdörtgen çiz, 50 mm ekstrüze et, boyutları doğrula ve kaydet."*

---

## 3. Tüm MCP İstemcileriyle Kullanım

`install.ps1` derlenmiş sunucuyu `%LOCALAPPDATA%\SolidWorks-Agent\bin\SolidWorksMcpServer.exe` yoluna kurar (Antigravity ayarlarını otomatik günceller). Aynı `.exe`'yi diğer MCP istemcilerine de doğrudan bağlayabilirsiniz:

<details>
<summary><strong>Claude Desktop</strong> (<code>%APPDATA%\Claude\claude_desktop_config.json</code>)</summary>

```json
{
  "mcpServers": {
    "solidworks-mcp": {
      "command": "C:\\Users\\<KULLANICI_ADINIZ>\\AppData\\Local\\SolidWorks-Agent\\bin\\SolidWorksMcpServer.exe",
      "args": ["--mcp", "--v4"]
    }
  }
}
```

</details>

<details>
<summary><strong>Claude Code</strong> (<code>claude mcp add</code> veya proje kökünde <code>.mcp.json</code>)</summary>

```powershell
claude mcp add solidworks-mcp -- "$env:LOCALAPPDATA\SolidWorks-Agent\bin\SolidWorksMcpServer.exe" --mcp --v4
```

</details>

<details>
<summary><strong>Cursor</strong> (<code>.cursor/mcp.json</code>)</summary>

```json
{
  "mcpServers": {
    "solidworks-mcp": {
      "command": "C:\\Users\\<KULLANICI_ADINIZ>\\AppData\\Local\\SolidWorks-Agent\\bin\\SolidWorksMcpServer.exe",
      "args": ["--mcp", "--v4"]
    }
  }
}
```

</details>

---

## 4. Desteklenen 45 MCP Aracı (`V1.0001`)

### Oturum & Temel Parça Modelleme (1–15)
| Araç Adı | Açıklama |
| :--- | :--- |
| `detect_solidworks` | Çalışan SolidWorks oturumunu tespit eder, COM ile bağlanır veya isteğe bağlı başlatır. |
| `get_active_document` | Aktif belgenin adını, tipini (`Part`/`Assembly`/`Drawing`) ve katı gövde özetini okur. |
| `create_part_document` | `MMGS` (`mm`, `g`, `s`) birim sisteminde yeni bir Parça belgesi açar. |
| `create_reference_plane` | Ofsetli veya açılı referans düzlemi (`RefPlane`) oluşturur. |
| `create_sketch` | Belirtilen düzlemde ölçülendirilmiş ve kısıtlanmış 2B temel eskiz (`rectangle`, `center_rectangle`, `circle`) oluşturur. |
| `create_polygon_sketch` | Çokgen veya teğet yay geçişli karmaşık profilleri (kam, rotor, epitrokoid vb.) analitik çizgi/yay olarak çizer. |
| `extrude_sketch` | 2B çizimi katı gövdeye (`Boss-Extrude`, opsiyonel `feature_name` ve `target_body_scope`) dönüştürür. |
| `cut_extrude_sketch` | 2B çizimi kullanarak katı gövdeden kesme (`Cut-Extrude`) yapar. |
| `revolve_sketch` | 2B profili eksen etrafında döndürerek (`Revolve`) katı oluşturur. |
| `loft_sections` | İki veya daha fazla kesit eskizi arasında `Loft` katı oluşturur. |
| `sweep_profile` | Bir kesit profilini yol eskizi boyunca süpürerek (`Sweep`) katı oluşturur. |
| `pattern_feature` | Seçili unsuru doğrusal (`linear`) veya dairesel (`circular`) olarak çoğaltır. |
| `add_fillet` | Belirtilen kenar koordinatlarına veya tüm keskin kenarlara radyüs (`Fillet`) ekler. |
| `add_chamfer` | Belirtilen kenarlara pah (`Chamfer`) kırar. |
| `create_hex_bolt` | ISO standartlarında helisel dişli altıgen başlı cıvata oluşturur. |

### 3B Eskiz, Yüzey, Çok Gövdeli Katı & Unsur İşlemleri (16–29)
| Araç Adı | Açıklama |
| :--- | :--- |
| `create_world_polygon_sketch` | 3B dünya koordinatlarında (`[x,y,z,r]`, daire, elips, doğru, yay, çoklu döngü) analitik eskiz oluşturur. |
| `create_3d_line_sketch` | İki 3B nokta arasında 3B çizim doğrusu (sweep yolu veya eksen) oluşturur. |
| `create_plane_from_points` | Başlangıç noktası ve normal doğrultusuyla/hedef noktasıyla dik referans düzlemi oluşturur. |
| `replace_sketch_polygon` | Mevcut eskizin geometrisini 3B dünya koordinatlı analitik poligonla günceller. |
| `mirror_features` | Seçili unsurları veya katı gövdeleri referans düzlemine göre aynalar (`InsertMirrorFeature2`). |
| `rename_feature` | Unsur ağacındaki unsurun adını değiştirir. |
| `delete_feature` | Adlandırılmış unsurları unsur ağacından siler. |
| `list_bodies` | Aktif parçadaki katı ve yüzey gövdelerini listeler. |
| `combine_bodies` | Katı gövdeleri boolean birleştirir, çıkarır veya kesişim alır (`subtract`/`add`/`intersect`). |
| `fillet_edges_safe` | Aralık/açı filtreli, geri dönüş yarıçaplı ve `max_seconds` zaman bütçeli güvenli kenar radyusu uygular. |
| `split_line_project` | 2B eskizi hedef yüzeylere yansıtarak Ayrılma Çizgisi (`Split Line`) oluşturur (yön doğrulamalı). |
| `thicken_face_to_solid_body` | Seçili yüzeyden `0 mm` Offset Surface + Merge=OFF Thicken ile ayrı katı gövde üretir. |
| `extrude_face_convert_entities` | Düzlemsel SplitLine yüzeyinde `Convert Entities` + seçili gövde kapsamlı `Boss-Extrude` oluşturur (`ΔV > 0` kontrollü). |
| `delete_face_patch` | Seçili yüzeyleri `Delete and Patch` ile silip komşu yüzeylerle hemzemin biçimde yamar. |

### B-Rep / CFD Denetim, Görünüm & Dışa Aktarım (30–41)
| Araç Adı | Açıklama |
| :--- | :--- |
| `inspect_feature_tree` | Unsur ağacını, rebuild sağlığını ve `X/Y/Z` boyut doğrulamasını raporlar (`force_rebuild: false` varsayılanlı hızlı okuma). |
| `inspect_cfd_geometry` | Kısa kenar, dar yüzey, dar dihedral açı ve B-Rep Check3 kalitesini denetler (`FaceNormCache` destekli). |
| `inspect_faces` | Alan, yüzey tipi, unsur adı, normal yönü ve bounding box filtresiyle B-Rep yüzeylerini listeler. |
| `inspect_shell_profile` | Seçilen yüzeyin `X`/`Y`/`Z` ekseni boyunca kesit profilini ve opsiyonel Loft kesit noktalarını döndürür. |
| `inspect_sketch` | Mevcut eskizin doğru ve yay segmentlerini 3B dünya koordinatlarında (`mm`) döndürür. |
| `check_part_body_interference` | Çok gövdeli Parça belgesinde Check3, Parasolid çakışma hacmi ve `ClosestDistance` temas kontrolü yapar. |
| `audit_cad_model` | Çok gövdeli B-Rep Check3, ağaç hata taraması, gövde teması, opsiyonel SplitLine düzlemsellik ve STEP AP214 round-trip doğrulaması yapar. |
| `capture_views` | Aktif belgeden çoklu açılı PNG görüntü yakalar. |
| `hide_ref_geometry` | Referans düzlemleri ve eskizleri gizleyerek temiz 3B görünüm sağlar. |
| `save_document` | Modeli kaydeder (`overwrite: false` korumalı). |
| `export_document` | Aktif modeli `.step` (AP214), `.stp`, `.x_t` veya `.stl` formatında dışa aktarır. |
| `set_feature_appearance` | Seçili unsurlara, gövdelere veya parçaya renk, şeffaflık ve malzeme/cam görünümü uygular. |

### Montaj, Mating & Kinematik Simülasyon (42–45)
| Araç Adı | Açıklama |
| :--- | :--- |
| `create_assembly_and_add_components` | Yeni montaj (`Assembly`) açar veya aktif montaja parça bileşenleri ekler. |
| `add_assembly_mate` | Topolojik yüz veya düzlem seçimiyle `concentric`, `coincident`, `distance`, `angle` veya `gear` ilişkisi kurar. |
| `check_assembly_interference` | Statik veya açısal tarama (`0–360°`) ile montaj çakışma hacmini (`mm³`) doğrular. |
| `animate_mechanism` | Belirli bir açı montaj ilişkisini sürerek mekanizmayı canlı olarak hareketlendirir ve kare dışa aktarabilir. |

---

## 5. Proje Dizin Yapısı

```text
SolidWorks-Agent/
├── .agents/
│   ├── skills/solidworks-autonomous-cad/  # Ana 45 araçlı CAD skill'i ve DIN/ISO standartları
│   ├── plugins/solidworks-mcp/            # Çalışma alanı eklenti tanımı ve kuralları
│   └── mcp_config.example.json            # Örnek MCP yapılandırması
├── .github/                               # Issue ve PR şablonları
├── src/
│   ├── Program.cs                         # Giriş noktası (MCP Stdio + CLI/--cli-file/--cli-b64 + HUD Test)
│   ├── McpServer.cs                       # JSON-RPC 2.0 MCP sunucusu, iptal yönetimi ve 45 araç şeması
│   ├── SolidWorksController.cs            # SolidWorks COM/API kontrolcüsü ve B-Rep/CFD doğrulayıcı
│   ├── CadHudOverlay.cs                   # Canlı CAD işlem durumu arayüzü
│   └── Logger.cs                          # Günlük kaydı (logs/solidworks-mcp.log)
├── AGENTS.md                              # Çalışma alanı kuralları
├── SolidWorksMcpServer.csproj             # .NET Framework 4.8 proje dosyası
├── build.ps1                              # Tek komutla derleme betiği
├── KURULUM.bat                            # Çift tıklamalı tek tık kurulum başlatıcısı
├── install.ps1                            # Otomatik SolidWorks DLL + derleme + skill kurulum betiği
└── uninstall.ps1                          # Temiz kaldırma betiği
```

---

## 6. Komut Satırı (CLI), Güncelleme ve Kaldırma

```powershell
# SolidWorks sürümünüz değiştiyse Interop DLL'leri yenileyip yeniden derleme:
powershell -ExecutionPolicy Bypass -File .\install.ps1 -RefreshInterop

# Tekil CLI testi (kurulum sonrası):
"$env:LOCALAPPDATA\SolidWorks-Agent\bin\SolidWorksMcpServer.exe" --cli detect_solidworks '{"connect_com":false,"start_if_not_running":false}'

# Antigravity kurulumunu kaldırma:
powershell -ExecutionPolicy Bypass -File .\uninstall.ps1
```

---

## 7. Katkı ve Güvenlik

- Katkı sağlamak için [CONTRIBUTING.md](CONTRIBUTING.md) dosyasına göz atabilirsiniz.
- Güvenlik bildirimleri ve yerel çalışma prensipleri için [SECURITY.md](SECURITY.md) dosyasını inceleyin.

## 8. Lisans

Bu proje [MIT Lisansı](LICENSE) altında lisanslanmıştır. SOLIDWORKS® ve `SolidWorks.Interop.*.dll` dosyaları Dassault Systèmes'e aittir; bu repoya dahil edilmez ve kurulum sırasında kullanıcının kendi yerel SOLIDWORKS kurulumundan alınır.

## 9. Geliştirici

**Ahmet Hıdır** — Makine Mühendisliği Öğrencisi · Otomotiv, HPDC & CAD Otomasyonu  
[Portföy (`mrhidir.com.tr`)](https://mrhidir.com.tr) · [LinkedIn](https://www.linkedin.com/in/ahmet-hidir-1266a7262) · [GitHub (`@HoraciaHidir`)](https://github.com/HoraciaHidir)
