using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidWorksMcp
{
    public class SolidWorksController
    {
        private ISldWorks _swApp;
        private readonly string _workspaceRoot;
        private readonly string _defaultOutputDir;
        private volatile bool _cancelRequested;

        public SolidWorksController(string workspaceRoot)
        {
            _workspaceRoot = workspaceRoot;
            _defaultOutputDir = Path.Combine(workspaceRoot, "output");
            if (!Directory.Exists(_defaultOutputDir))
            {
                Directory.CreateDirectory(_defaultOutputDir);
            }
        }

        public void RequestCancel()
        {
            _cancelRequested = true;
        }

        public void ResetCancel()
        {
            _cancelRequested = false;
        }

        private void ThrowIfCancelled()
        {
            if (_cancelRequested)
            {
                throw new OperationCanceledException("Islem istemci iptali (notifications/cancelled) ile durduruldu.");
            }
        }

        private static bool IsRpcDisconnectException(Exception ex)
        {
            Exception cur = ex;
            while (cur != null)
            {
                var comEx = cur as COMException;
                if (comEx != null)
                {
                    int hr = comEx.ErrorCode;
                    if (hr == unchecked((int)0x800706BA) ||
                        hr == unchecked((int)0x80010108) ||
                        hr == unchecked((int)0x800706BE))
                    {
                        return true;
                    }
                }
                string msg = cur.Message ?? "";
                if (msg.IndexOf("0x800706BA", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    msg.IndexOf("0x80010108", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    msg.IndexOf("RPC_E_DISCONNECTED", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
                cur = cur.InnerException;
            }
            return false;
        }

        private IModelDoc2 GetActiveDocChecked(out ISldWorks app, int requiredDocType = -1)
        {
            app = null;
            IModelDoc2 doc = null;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    app = GetConnectedApp(false, true);
                    doc = (IModelDoc2)app.ActiveDoc;
                    if (doc != null)
                    {
                        int dtype = doc.GetType();
                        if (requiredDocType >= 0 && dtype != requiredDocType)
                        {
                            string expectedName = requiredDocType == (int)swDocumentTypes_e.swDocPART ? "Parca (Part)" : "Montaj (Assembly)";
                            throw new InvalidOperationException("Aktif belge bir " + expectedName + " belgesi degil.");
                        }
                    }
                    break;
                }
                catch (Exception ex)
                {
                    if (attempt == 0 && IsRpcDisconnectException(ex))
                    {
                        Logger.Warn("SolidWorks COM baglantisi koptu (RPC hatasi). ROT uzerinden yeniden baglanti deneniyor: " + ex.Message);
                        _swApp = null;
                        app = null;
                        doc = null;
                        continue;
                    }
                    throw;
                }
            }

            if (doc == null)
            {
                throw new InvalidOperationException("Aktif bir SolidWorks belgesi yok.");
            }
            return doc;
        }

        public static double MmToMeters(double mm)
        {
            return mm / 1000.0;
        }

        public static double MetersToMm(double meters)
        {
            return Math.Round(meters * 1000.0, 4);
        }

        private ISldWorks GetConnectedApp(bool startIfNotRunning = true, bool visible = true)
        {
            // Verify cached COM object is still alive
            if (_swApp != null)
            {
                try
                {
                    string rev = _swApp.RevisionNumber();
                    if (!string.IsNullOrEmpty(rev))
                    {
                        return _swApp;
                    }
                }
                catch
                {
                    _swApp = null;
                }
            }

            Process[] procs = Process.GetProcessesByName("SLDWORKS");
            bool isProcessRunning = procs != null && procs.Length > 0;

            if (isProcessRunning)
            {
                string[] progIds = new string[] { "SldWorks.Application", "SldWorks.Application.34" };
                for (int attempt = 0; attempt < 6; attempt++)
                {
                    foreach (string pid in progIds)
                    {
                        try
                        {
                            _swApp = (ISldWorks)Marshal.GetActiveObject(pid);
                            if (_swApp != null)
                            {
                                if (visible)
                                {
                                    try { _swApp.Visible = true; } catch { }
                                    try { _swApp.UserControl = true; } catch { }
                                }
                                Logger.Info("Connected to running SolidWorks instance via Marshal.GetActiveObject(" + pid + ").");
                                return _swApp;
                            }
                        }
                        catch
                        {
                        }
                    }
                    Thread.Sleep(400);
                }

                Logger.Warn("Marshal.GetActiveObject did not find ROT entry while SLDWORKS is running. Blocking second SLDWORKS instance creation to prevent journal/session warning beeps.");
                throw new InvalidOperationException(
                    "SolidWorks (SLDWORKS.exe) calisiyor ancak mevcut alt kabuk oturumundan COM ROT kaydina erisilemedi. Ikinci bir SolidWorks oturumu acilmasi (hata sesini onlemek icin) engellendi.");
            }

            if (!startIfNotRunning)
            {
                throw new InvalidOperationException(
                    "SolidWorks su anda calismiyor (SLDWORKS.exe bulunamadi). Otomatik baslatmak icin 'start_if_not_running: true' parametresini kullanin veya SolidWorks'u acin.");
            }

            Logger.Info("Starting new SolidWorks session via ProgID 'SldWorks.Application'...");
            Type progType = Type.GetTypeFromProgID("SldWorks.Application");
            if (progType == null)
            {
                throw new InvalidOperationException("COM ProgID 'SldWorks.Application' kayit defterinde bulunamadi.");
            }

            _swApp = (ISldWorks)Activator.CreateInstance(progType);
            if (visible)
            {
                try { _swApp.Visible = true; } catch { }
                try { _swApp.UserControl = true; } catch { }
            }

            // Wait until SolidWorks finishes startup initialization
            for (int i = 0; i < 60; i++)
            {
                try
                {
                    string rev = _swApp.RevisionNumber();
                    bool startupDone = false;
                    try { startupDone = _swApp.StartupProcessCompleted; } catch { startupDone = !string.IsNullOrEmpty(rev); }
                    if (!string.IsNullOrEmpty(rev) && startupDone)
                    {
                        break;
                    }
                }
                catch
                {
                }
                Thread.Sleep(500);
            }

            if (visible)
            {
                try { _swApp.Visible = true; } catch { }
                try { _swApp.UserControl = true; } catch { }
            }

            Logger.Info("SolidWorks session started and ready. Revision: " + _swApp.RevisionNumber());
            return _swApp;
        }

        // 1. Detect a running SolidWorks instance (and optionally connect/launch)
        public Dictionary<string, object> DetectSolidWorks(bool connectCom, bool startIfNotRunning, bool visible)
        {
            Logger.Info(string.Format("DetectSolidWorks called (connectCom={0}, startIfNotRunning={1}, visible={2})",
                connectCom, startIfNotRunning, visible));
            CadHudOverlay.UpdateStatus(
                "DOĞRULANIYOR",
                "SolidWorks oturumuna bağlanılıyor...",
                startIfNotRunning ? "COM ROT + oturum başlatma kontrolü" : "COM ROT bağlantısı aranıyor",
                15);

            var result = new Dictionary<string, object>();
            Process[] procs = Process.GetProcessesByName("SLDWORKS");
            var procList = new List<Dictionary<string, object>>();

            foreach (Process p in procs)
            {
                var pInfo = new Dictionary<string, object>();
                pInfo["pid"] = p.Id;
                pInfo["process_name"] = p.ProcessName;
                try { pInfo["main_window_title"] = p.MainWindowTitle ?? ""; } catch { pInfo["main_window_title"] = ""; }
                procList.Add(pInfo);
            }

            result["process_running"] = procList.Count > 0;
            result["process_count"] = procList.Count;
            result["processes"] = procList;

            if (connectCom || startIfNotRunning)
            {
                if (procList.Count > 0 || startIfNotRunning)
                {
                    ISldWorks app = GetConnectedApp(startIfNotRunning, visible);
                    string revision = app.RevisionNumber();
                    int pid = app.GetProcessID();
                    bool isVis = app.Visible;
                    IModelDoc2 activeDoc = (IModelDoc2)app.ActiveDoc;

                    result["com_connected"] = true;
                    result["revision_number"] = revision;
                    result["solidworks_pid"] = pid;
                    result["visible"] = isVis;
                    result["has_active_document"] = activeDoc != null;
                    if (activeDoc != null)
                    {
                        result["active_document_title"] = activeDoc.GetTitle();
                        result["active_document_type"] = GetDocTypeName(activeDoc.GetType());
                        result["active_document_path"] = activeDoc.GetPathName() ?? "";
                    }
                }
                else
                {
                    result["com_connected"] = false;
                    result["message"] = "SolidWorks calismiyor. Baslatmak icin start_if_not_running=true verin.";
                }
            }
            else
            {
                result["com_connected"] = false;
            }

            return result;
        }

        // 2. Read the active document name, type, and geometry summary
        public Dictionary<string, object> GetActiveDocument()
        {
            Logger.Info("GetActiveDocument called.");
            CadHudOverlay.UpdateStatus("DOĞRULANIYOR", "Aktif belge okunuyor...", "Belge türü ve kütle bilgileri denetleniyor", 20);
            ISldWorks app = GetConnectedApp(false, true);
            IModelDoc2 doc = (IModelDoc2)app.ActiveDoc;

            var result = new Dictionary<string, object>();
            if (doc == null)
            {
                result["has_active_document"] = false;
                result["message"] = "SolidWorks'te su anda acik/aktif bir belge yok.";
                return result;
            }

            int docTypeInt = doc.GetType();
            result["has_active_document"] = true;
            result["title"] = doc.GetTitle();
            result["path"] = doc.GetPathName() ?? "";
            result["document_type_id"] = docTypeInt;
            result["document_type"] = GetDocTypeName(docTypeInt);

            try
            {
                IConfiguration activeCfg = (IConfiguration)doc.GetActiveConfiguration();
                if (activeCfg != null)
                {
                    result["active_configuration"] = activeCfg.Name;
                }
            }
            catch
            {
            }

            if (docTypeInt == (int)swDocumentTypes_e.swDocPART)
            {
                result["geometry_summary"] = GetSolidGeometrySummary(doc);
            }

            return result;
        }

        // 3. Create a new Part document
        public Dictionary<string, object> CreatePartDocument(string customTemplatePath = null)
        {
            Logger.Info("CreatePartDocument called.");
            CadHudOverlay.UpdateStatus("ÇİZİYOR", "Yeni parça belgesi açılıyor...", "Birim sistemi: MMGS", 25);
            ISldWorks app = GetConnectedApp(true, true);

            string templatePath = ResolvePartTemplatePath(app, customTemplatePath);
            Logger.Info("Using Part template: " + templatePath);

            object newDocObj = app.NewDocument(templatePath, 0, 0.0, 0.0);
            IModelDoc2 doc = newDocObj as IModelDoc2;
            if (doc == null)
            {
                doc = (IModelDoc2)app.ActiveDoc;
            }

            if (doc == null)
            {
                throw new InvalidOperationException("Yeni Parca (Part) belgesi olusturulamadi. Sablon yolu: " + templatePath);
            }

            // Ensure document display units are MMGS (Millimetre, Gram, Second)
            try
            {
                doc.Extension.SetUserPreferenceInteger(
                    (int)swUserPreferenceIntegerValue_e.swUnitSystem,
                    (int)swUserPreferenceOption_e.swDetailingNoOptionSpecified,
                    (int)swUnitSystem_e.swUnitSystem_MMGS);
            }
            catch (Exception ex)
            {
                Logger.Warn("Could not set MMGS unit preference: " + ex.Message);
            }

            var result = new Dictionary<string, object>();
            result["success"] = true;
            result["title"] = doc.GetTitle();
            result["document_type"] = GetDocTypeName(doc.GetType());
            result["template_used"] = templatePath;
            result["units"] = "MMGS (mm, g, s) - API internal: meters";

            Logger.Info("Created new Part document: " + doc.GetTitle());
            return result;
        }

        // 4. Create a dimensionally constrained sketch
        public Dictionary<string, object> CreateSketch(
            string planeName,
            string shape,
            double widthMm,
            double heightMm,
            double diameterMm,
            double centerXMm,
            double centerYMm,
            bool addDimensions)
        {
            Logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "CreateSketch called: plane={0}, shape={1}, widthMm={2}, heightMm={3}, diameterMm={4}, center=({5},{6}), addDimensions={7}",
                planeName, shape, widthMm, heightMm, diameterMm, centerXMm, centerYMm, addDimensions));
            CadHudOverlay.UpdateStatus(
                "ÇİZİYOR",
                "Eskiz (Sketch) oluşturuluyor...",
                string.Format(CultureInfo.InvariantCulture, "{0} düzleminde {1} profili çiziliyor", string.IsNullOrWhiteSpace(planeName) ? "Front" : planeName, shape ?? "rectangle"),
                40);

            ISldWorks app = GetConnectedApp(false, true);
            IModelDoc2 doc = (IModelDoc2)app.ActiveDoc;
            if (doc == null)
            {
                throw new InvalidOperationException("Aktif bir SolidWorks belgesi yok. Once create_part_document cagirin.");
            }
            if (doc.GetType() != (int)swDocumentTypes_e.swDocPART)
            {
                throw new InvalidOperationException("Aktif belge bir Parca (Part) belgesi degil.");
            }

            string normShape = (shape ?? "rectangle").Trim().ToLowerInvariant();
            if (normShape == "rect" || normShape == "corner_rectangle" || normShape == "square")
            {
                normShape = "rectangle";
            }

            if (normShape == "rectangle" || normShape == "center_rectangle")
            {
                if (widthMm <= 0 || heightMm <= 0)
                {
                    throw new ArgumentException("Dikdortgen cizimi icin width_mm ve height_mm 0'dan buyuk olmalidir.");
                }
            }
            else if (normShape == "circle")
            {
                if (diameterMm <= 0)
                {
                    throw new ArgumentException("Daire cizimi icin diameter_mm 0'dan buyuk olmalidir.");
                }
            }
            else
            {
                throw new ArgumentException("Desteklenmeyen sekil: '" + shape + "'. Desteklenenler: 'rectangle', 'center_rectangle', 'circle'.");
            }

            // If a sketch is currently open, exit it cleanly first
            if (doc.SketchManager.ActiveSketch != null)
            {
                Logger.Warn("An active sketch was already open; exiting it before creating new sketch.");
                doc.SketchManager.InsertSketch(true);
            }

            doc.ClearSelection2(true);

            // Select reference plane in a language-independent way
            string resolvedPlaneName;
            IFeature planeFeat = FindReferencePlane(doc, planeName, out resolvedPlaneName);
            if (planeFeat == null)
            {
                throw new InvalidOperationException("Referans duzlemi bulunamadi: " + planeName);
            }

            bool planeSelected = SelectReferencePlane(doc, planeFeat);
            if (!planeSelected)
            {
                throw new InvalidOperationException("Referans duzlemi secilemedi: " + resolvedPlaneName);
            }

            // Disable modal input dimension popup during API dimension creation
            bool prevInputDimVal = false;
            try
            {
                prevInputDimVal = app.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate);
                app.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, false);
            }
            catch (Exception ex)
            {
                Logger.Warn("Could not toggle swInputDimValOnCreate: " + ex.Message);
            }

            var addedDimensions = new List<Dictionary<string, object>>();
            string sketchFeatureName = "";
            string constraintStatusName = "Unknown";
            int segmentCount = 0;

            try
            {
                // Enter sketch mode on selected plane and enable Sketch DB mode for speed
                doc.SketchManager.InsertSketch(true);
                SetSketchDatabaseMode(doc, true);

                double cxM = MmToMeters(centerXMm);
                double cyM = MmToMeters(centerYMm);

                if (normShape == "rectangle" || normShape == "center_rectangle")
                {
                    double wM = MmToMeters(widthMm);
                    double hM = MmToMeters(heightMm);

                    object segArrayObj;
                    double x1, y1, x2, y2;
                    if (normShape == "center_rectangle")
                    {
                        x1 = cxM;
                        y1 = cyM;
                        x2 = cxM + (wM / 2.0);
                        y2 = cyM + (hM / 2.0);
                        segArrayObj = doc.SketchManager.CreateCenterRectangle(x1, y1, 0.0, x2, y2, 0.0);
                    }
                    else
                    {
                        x1 = cxM;
                        y1 = cyM;
                        x2 = cxM + wM;
                        y2 = cyM + hM;
                        segArrayObj = doc.SketchManager.CreateCornerRectangle(x1, y1, 0.0, x2, y2, 0.0);
                    }

                    object[] segs = segArrayObj as object[];
                    if (segs == null || segs.Length == 0)
                    {
                        throw new InvalidOperationException("Dikdortgen cizim segmentleri olusturulamadi.");
                    }
                    segmentCount = segs.Length;

                    ISketchSegment horizSeg = null;
                    ISketchSegment vertSeg = null;
                    double horizMidX = wM / 2.0, horizY = 0.0;
                    double vertX = 0.0, vertMidY = hM / 2.0;

                    foreach (object sObj in segs)
                    {
                        ISketchSegment seg = sObj as ISketchSegment;
                        ISketchLine line = sObj as ISketchLine;
                        if (seg == null || line == null) continue;

                        ISketchPoint sp = (ISketchPoint)line.GetStartPoint2();
                        ISketchPoint ep = (ISketchPoint)line.GetEndPoint2();
                        if (sp == null || ep == null) continue;

                        double dy = Math.Abs(sp.Y - ep.Y);
                        double dx = Math.Abs(sp.X - ep.X);

                        if (dy < 1e-6 && dx > 1e-6 && horizSeg == null)
                        {
                            horizSeg = seg;
                            horizMidX = (sp.X + ep.X) / 2.0;
                            horizY = sp.Y;
                        }
                        else if (dx < 1e-6 && dy > 1e-6 && vertSeg == null)
                        {
                            vertSeg = seg;
                            vertX = sp.X;
                            vertMidY = (sp.Y + ep.Y) / 2.0;
                        }
                    }

                    if (addDimensions)
                    {
                        if (horizSeg != null)
                        {
                            doc.ClearSelection2(true);
                            horizSeg.Select4(false, null);
                            IDisplayDimension dispW = (IDisplayDimension)doc.AddDimension2(horizMidX, horizY - 0.01, 0.0);
                            if (dispW != null)
                            {
                                IDimension dimW = (IDimension)dispW.GetDimension2(0);
                                if (dimW != null)
                                {
                                    dimW.SetSystemValue3(wM, (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null);
                                    var dInfo = new Dictionary<string, object>();
                                    dInfo["parameter"] = "width";
                                    dInfo["name"] = dimW.FullName;
                                    dInfo["value_mm"] = MetersToMm(dimW.SystemValue);
                                    addedDimensions.Add(dInfo);
                                }
                            }
                        }

                        if (vertSeg != null)
                        {
                            doc.ClearSelection2(true);
                            vertSeg.Select4(false, null);
                            IDisplayDimension dispH = (IDisplayDimension)doc.AddDimension2(vertX - 0.01, vertMidY, 0.0);
                            if (dispH != null)
                            {
                                IDimension dimH = (IDimension)dispH.GetDimension2(0);
                                if (dimH != null)
                                {
                                    dimH.SetSystemValue3(hM, (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null);
                                    var dInfo = new Dictionary<string, object>();
                                    dInfo["parameter"] = "height";
                                    dInfo["name"] = dimH.FullName;
                                    dInfo["value_mm"] = MetersToMm(dimH.SystemValue);
                                    addedDimensions.Add(dInfo);
                                }
                            }
                        }
                    }
                }
                else if (normShape == "circle")
                {
                    double dM = MmToMeters(diameterMm);
                    double rM = dM / 2.0;
                    ISketchSegment circleSeg = (ISketchSegment)doc.SketchManager.CreateCircleByRadius(cxM, cyM, 0.0, rM);
                    if (circleSeg == null)
                    {
                        throw new InvalidOperationException("Daire cizim segmenti olusturulamadi.");
                    }
                    segmentCount = 1;

                    if (addDimensions)
                    {
                        doc.ClearSelection2(true);
                        circleSeg.Select4(false, null);
                        IDisplayDimension dispD = (IDisplayDimension)doc.AddDimension2(cxM + rM + 0.01, cyM + rM + 0.01, 0.0);
                        if (dispD != null)
                        {
                            IDimension dimD = (IDimension)dispD.GetDimension2(0);
                            if (dimD != null)
                            {
                                dimD.SetSystemValue3(dM, (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null);
                                var dInfo = new Dictionary<string, object>();
                                dInfo["parameter"] = "diameter";
                                dInfo["name"] = dimD.FullName;
                                dInfo["value_mm"] = MetersToMm(dimD.SystemValue);
                                addedDimensions.Add(dInfo);
                            }
                        }
                    }
                }

                // Inspect active sketch constraint status before closing sketch
                ISketch activeSk = doc.SketchManager.ActiveSketch;
                if (activeSk != null)
                {
                    int cs = activeSk.GetConstrainedStatus();
                    constraintStatusName = GetConstrainedStatusName(cs);
                    IFeature skFeat = activeSk as IFeature;
                    if (skFeat != null)
                    {
                        sketchFeatureName = skFeat.Name;
                    }
                }

                SetSketchDatabaseMode(doc, false);
                doc.ClearSelection2(true);
                // Exit sketch
                doc.SketchManager.InsertSketch(true);
            }
            finally
            {
                SetSketchDatabaseMode(doc, false);
                try
                {
                    app.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, prevInputDimVal);
                }
                catch
                {
                }
            }

            doc.ViewZoomtofit2();

            // Find the created ProfileFeature name if not captured via cast
            if (string.IsNullOrEmpty(sketchFeatureName))
            {
                IFeature lastSk = FindLastSketchFeature(doc, null);
                if (lastSk != null)
                {
                    sketchFeatureName = lastSk.Name;
                }
            }

            var result = new Dictionary<string, object>();
            result["success"] = true;
            result["sketch_name"] = sketchFeatureName;
            result["plane_used"] = resolvedPlaneName;
            result["shape"] = normShape;
            result["segment_count"] = segmentCount;
            result["constraint_status"] = constraintStatusName;
            result["dimensions_added"] = addedDimensions;
            if (normShape == "circle")
            {
                result["requested_diameter_mm"] = diameterMm;
            }
            else
            {
                result["requested_width_mm"] = widthMm;
                result["requested_height_mm"] = heightMm;
            }

            Logger.Info(string.Format("Created sketch '{0}' on plane '{1}' ({2}), status={3}, dims={4}",
                sketchFeatureName, resolvedPlaneName, normShape, constraintStatusName, addedDimensions.Count));
            return result;
        }

        // 5. Extrude sketch into a 3D solid (or cut)
        public Dictionary<string, object> ExtrudeSketch(
            double depthMm,
            string sketchName,
            string direction,
            bool reverseDirection,
            bool merge,
            double draftAngleDeg,
            bool isCut,
            string featureName = null,
            string targetBodyScope = null)
        {
            Logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "ExtrudeSketch called: depthMm={0}, sketchName={1}, direction={2}, reverse={3}, merge={4}, draftDeg={5}, isCut={6}",
                depthMm, sketchName ?? "<latest>", direction ?? "blind", reverseDirection, merge, draftAngleDeg, isCut));

            if (depthMm <= 0)
            {
                throw new ArgumentException("Ekstruzyon derinligi (depth_mm) 0'dan buyuk olmalidir.");
            }

            string hudDir = string.IsNullOrWhiteSpace(direction) ? "blind" : direction.Trim();
            if (isCut)
            {
                CadHudOverlay.UpdateStatus(
                    "ÇİZİYOR",
                    "Kesme (Cut-Extrude) işlemi yapılıyor...",
                    string.Format(CultureInfo.InvariantCulture, "Derinlik: {0:0.##} mm ({1})", depthMm, hudDir),
                    70);
            }
            else
            {
                CadHudOverlay.UpdateStatus(
                    "ÇİZİYOR",
                    "Katı ekstrüzyon uygulanıyor...",
                    string.Format(CultureInfo.InvariantCulture, "Derinlik: {0:0.##} mm ({1})", depthMm, hudDir),
                    65);
            }

            ISldWorks app = GetConnectedApp(false, true);
            IModelDoc2 doc = (IModelDoc2)app.ActiveDoc;
            if (doc == null)
            {
                throw new InvalidOperationException("Aktif bir SolidWorks belgesi yok.");
            }
            if (doc.GetType() != (int)swDocumentTypes_e.swDocPART)
            {
                throw new InvalidOperationException("Aktif belge bir Parca (Part) belgesi degil.");
            }

            // If currently inside a sketch, exit sketch mode first so ProfileFeature is selectable cleanly
            if (doc.SketchManager.ActiveSketch != null)
            {
                doc.SketchManager.InsertSketch(true);
            }

            IFeature sketchFeat = FindLastSketchFeature(doc, sketchName);
            if (sketchFeat == null)
            {
                throw new InvalidOperationException(
                    string.IsNullOrEmpty(sketchName)
                        ? "Ekstruzyon yapilacak bir cizim (ProfileFeature) bulunamadi. Once create_sketch cagirin."
                        : "Belirtilen cizim bulunamadi: " + sketchName);
            }

            string targetSketchName = sketchFeat.Name;
            double depthMeters = MmToMeters(depthMm);
            string normDir = (direction ?? "blind").Trim().ToLowerInvariant();
            int endCond1 = (int)swEndConditions_e.swEndCondBlind;
            if (normDir == "midplane" || normDir == "mid_plane" || normDir == "mid")
            {
                endCond1 = (int)swEndConditions_e.swEndCondMidPlane;
            }
            else if (normDir == "through_all" || normDir == "throughall")
            {
                endCond1 = (int)swEndConditions_e.swEndCondThroughAll;
            }

            bool hasDraft = Math.Abs(draftAngleDeg) > 1e-6;
            double draftRad = Math.Abs(draftAngleDeg) * Math.PI / 180.0;
            bool draftInward = draftAngleDeg < 0;

            IFeatureManager featMgr;
            IModelView modView;
            IFeature createdFeat = null;

            FreezeViewportAndTree(doc, out featMgr, out modView);
            try
            {
                doc.ClearSelection2(true);
                bool selected = sketchFeat.Select2(false, 0);
                if (!selected)
                {
                    throw new InvalidOperationException("Cizim unsuru secilemedi: " + targetSketchName);
                }

                if (isCut)
                {
                    createdFeat = doc.FeatureManager.FeatureCut4(
                        true,               // Sd
                        false,              // Flip
                        reverseDirection,   // Dir
                        endCond1,           // T1
                        0,                  // T2
                        depthMeters,        // D1
                        0.0,                // D2
                        hasDraft,           // Dchk1
                        false,              // Dchk2
                        draftInward,        // Ddir1
                        false,              // Ddir2
                        draftRad,           // Dang1
                        0.0,                // Dang2
                        false,              // OffsetReverse1
                        false,              // OffsetReverse2
                        false,              // TranslateSurface1
                        false,              // TranslateSurface2
                        false,              // NormalCut
                        false,              // UseFeatScope
                        true,               // UseAutoSelect
                        false,              // AssemblyFeatureScope
                        false,              // AutoSelectComponents
                        false,              // PropagateFeatureToParts
                        (int)swStartConditions_e.swStartSketchPlane,
                        0.0,
                        false,
                        false
                    );
                }
                else
                {
                    bool useExplicitScope = merge && !string.IsNullOrWhiteSpace(targetBodyScope);
                    IBody2 scopeBody = null;
                    if (useExplicitScope)
                    {
                        scopeBody = FindSolidBodyByScope((IPartDoc)doc, targetBodyScope);
                        if (scopeBody == null)
                        {
                            throw new InvalidOperationException("Hedef birlestirme govdesi bulunamadi: " + targetBodyScope);
                        }
                        ISelectionMgr smScope = (ISelectionMgr)doc.SelectionManager;
                        SelectData sd8 = (SelectData)smScope.CreateSelectData();
                        if (sd8 != null) sd8.Mark = 8;
                        scopeBody.Select2(true, sd8);
                    }

                    createdFeat = doc.FeatureManager.FeatureExtrusion3(
                        true,               // Sd (single direction / midplane)
                        false,              // Flip
                        reverseDirection,   // Dir
                        endCond1,           // T1
                        0,                  // T2
                        depthMeters,        // D1
                        0.0,                // D2
                        hasDraft,           // Dchk1
                        false,              // Dchk2
                        draftInward,        // Ddir1
                        false,              // Ddir2
                        draftRad,           // Dang1
                        0.0,                // Dang2
                        false,              // OffsetReverse1
                        false,              // OffsetReverse2
                        false,              // TranslateSurface1
                        false,              // TranslateSurface2
                        merge,              // Merge
                        useExplicitScope,   // UseFeatScope
                        !useExplicitScope,  // UseAutoSelect
                        (int)swStartConditions_e.swStartSketchPlane,
                        0.0,                // StartOffset
                        false               // FlipStartOffset
                    );

                    if (createdFeat != null && useExplicitScope && scopeBody != null)
                    {
                        EnsureExtrudeBodyScope(doc, createdFeat, scopeBody);
                    }
                }

                if (createdFeat == null)
                {
                    throw new InvalidOperationException(
                        string.Format("Ekstruzyon islemi basarisiz oldu (sketch='{0}', depth={1} mm). Cizimin kapali bir profil oldugundan emin olun.",
                            targetSketchName, depthMm));
                }

                if (!string.IsNullOrWhiteSpace(featureName))
                {
                    try { createdFeat.Name = featureName.Trim(); } catch { }
                }

                doc.ClearSelection2(true);
            }
            finally
            {
                RestoreViewportAndTree(featMgr, modView);
            }

            doc.ViewZoomtofit2();

            bool isWarning = false;
            int errCode = createdFeat.GetErrorCode2(out isWarning);

            var result = new Dictionary<string, object>();
            result["success"] = errCode == 0;
            result["status"] = errCode == 0 ? "Basarili" : "Sorunlu";
            result["feature_name"] = createdFeat.Name;
            result["feature_type"] = createdFeat.GetTypeName2();
            result["sketch_used"] = targetSketchName;
            result["requested_depth_mm"] = depthMm;
            result["direction"] = normDir;
            if (!isCut)
            {
                result["merge"] = merge;
            }
            result["geometry_summary"] = GetSolidGeometrySummary(doc);

            Logger.Info(string.Format("Extruded sketch '{0}' -> feature '{1}' ({2} mm), status=Basarili",
                targetSketchName, createdFeat.Name, depthMm));
            return result;
        }

        // 5b. Revolve sketch into a 3D solid around an axis or internal centerline (FeatureRevolve2)
        public Dictionary<string, object> RevolveSketch(
            string sketchName,
            string axisName,
            double angleDeg,
            bool merge,
            string featureName = null)
        {
            Logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "RevolveSketch called: sketchName={0}, axisName={1}, angleDeg={2}, merge={3}",
                sketchName ?? "<latest>", axisName ?? "<first_centerline>", angleDeg, merge));

            double absAngleDeg = Math.Abs(angleDeg);
            if (double.IsNaN(angleDeg) || double.IsInfinity(angleDeg) || absAngleDeg < 1e-6 || absAngleDeg > 360.0 + 1e-6)
            {
                throw new ArgumentException("Dondurme acisi (angle_deg) (0, 360] derece araliginda olmalidir (ornegin: 360.0).");
            }

            bool reverseDir = angleDeg < 0.0;
            double angleRad = Math.Min(absAngleDeg, 360.0) * Math.PI / 180.0;

            CadHudOverlay.UpdateStatus(
                "ÇİZİYOR",
                "Döndürerek katı oluşturma (Revolve) uygulanıyor...",
                string.Format(CultureInfo.InvariantCulture, "Açı: {0:0.#}° | Eksen: {1}", angleDeg, string.IsNullOrWhiteSpace(axisName) ? "İlk eksen çizgisi" : axisName.Trim()),
                65);

            ISldWorks app = GetConnectedApp(false, true);
            IModelDoc2 doc = (IModelDoc2)app.ActiveDoc;
            if (doc == null)
            {
                throw new InvalidOperationException("Aktif bir SolidWorks belgesi yok.");
            }
            if (doc.GetType() != (int)swDocumentTypes_e.swDocPART)
            {
                throw new InvalidOperationException("Aktif belge bir Parca (Part) belgesi degil.");
            }

            if (doc.SketchManager.ActiveSketch != null)
            {
                doc.SketchManager.InsertSketch(true);
            }

            IFeature sketchFeat = FindLastSketchFeature(doc, sketchName);
            if (sketchFeat == null)
            {
                throw new InvalidOperationException(
                    string.IsNullOrEmpty(sketchName)
                        ? "Dondurulecek bir cizim (ProfileFeature) bulunamadi. Once bir cizim olusturun."
                        : "Belirtilen cizim bulunamadi: " + sketchName);
            }

            string targetSketchName = sketchFeat.Name;
            string resolvedAxisDesc;
            bool axisIsInternal;
            IFeature axisRefFeat;
            ISketchSegment axisSeg;
            string axisSegFullId;

            if (!ResolveRevolveAxisTarget(
                doc, sketchFeat, targetSketchName, axisName,
                out resolvedAxisDesc, out axisIsInternal, out axisRefFeat, out axisSeg, out axisSegFullId))
            {
                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(axisName)
                        ? string.Format("'{0}' ciziminde varsayilan eksen/merkez cizgisi (centerline) bulunamadi. Bir merkez cizgisi ekleyin veya axis_name belirtin.", targetSketchName)
                        : string.Format("Belirtilen dondurme ekseni bulunamadi: '{0}' (cizim: '{1}').", axisName, targetSketchName));
            }

            IFeatureManager featMgr;
            IModelView modView;
            IFeature createdFeat = null;

            FreezeViewportAndTree(doc, out featMgr, out modView);
            try
            {
                // Attempt 1: Select sketch (Mark = 0) and explicit axis (Mark = 4)
                doc.ClearSelection2(true);
                sketchFeat.Select2(false, 0);
                bool axisSelected = SelectResolvedRevolveAxis(doc, axisRefFeat, axisSeg, axisSegFullId, axisName, 4, true);
                if (axisSelected)
                {
                    createdFeat = InvokeFeatureRevolve2(doc, reverseDir, angleRad, merge);
                }

                // Attempt 2: Axis first (Mark = 4), then Sketch (Mark = 0)
                if (createdFeat == null)
                {
                    doc.ClearSelection2(true);
                    if (SelectResolvedRevolveAxis(doc, axisRefFeat, axisSeg, axisSegFullId, axisName, 4, false)
                        && sketchFeat.Select2(true, 0))
                    {
                        createdFeat = InvokeFeatureRevolve2(doc, reverseDir, angleRad, merge);
                    }
                }

                // Attempt 3: Sketch-only auto-resolution for single internal centerline, or Mark = 16 for external RefAxis
                if (createdFeat == null && axisIsInternal)
                {
                    doc.ClearSelection2(true);
                    if (sketchFeat.Select2(false, 0))
                    {
                        createdFeat = InvokeFeatureRevolve2(doc, reverseDir, angleRad, merge);
                    }
                }
                else if (createdFeat == null)
                {
                    doc.ClearSelection2(true);
                    if (sketchFeat.Select2(false, 0)
                        && SelectResolvedRevolveAxis(doc, axisRefFeat, axisSeg, axisSegFullId, axisName, 16, true))
                    {
                        createdFeat = InvokeFeatureRevolve2(doc, reverseDir, angleRad, merge);
                    }
                }

                if (createdFeat == null)
                {
                    doc.ClearSelection2(true);
                    throw new InvalidOperationException(
                        string.Format("Revolve islemi (FeatureRevolve2) basarisiz oldu (sketch='{0}', axis='{1}', angle={2} deg). Profilin kapali ve eksen ile kesismediginden emin olun.",
                            targetSketchName, resolvedAxisDesc, angleDeg));
                }

                if (!string.IsNullOrWhiteSpace(featureName))
                {
                    try { createdFeat.Name = featureName.Trim(); } catch { }
                }

                doc.ClearSelection2(true);
            }
            finally
            {
                RestoreViewportAndTree(featMgr, modView);
            }

            doc.ViewZoomtofit2();

            bool isWarning = false;
            int errCode = 0;
            try { errCode = createdFeat.GetErrorCode2(out isWarning); } catch { }

            var result = new Dictionary<string, object>();
            result["success"] = errCode == 0;
            result["status"] = errCode == 0 ? "Basarili" : "Sorunlu";
            result["feature_name"] = createdFeat.Name;
            result["feature_type"] = createdFeat.GetTypeName2();
            result["sketch_used"] = targetSketchName;
            result["axis_used"] = resolvedAxisDesc;
            result["angle_deg"] = angleDeg;
            result["merge"] = merge;
            result["rebuild_healthy"] = errCode == 0;
            result["error_code"] = errCode;
            result["is_warning"] = isWarning;
            result["geometry_summary"] = GetSolidGeometrySummary(doc);

            Logger.Info(string.Format("Revolved sketch '{0}' around '{1}' -> feature '{2}' ({3} deg), errCode={4}",
                targetSketchName, resolvedAxisDesc, createdFeat.Name, angleDeg, errCode));
            return result;
        }

        // 5c. Add constant-radius fillet to B-Rep edges selected by nearest midpoint coordinates or all sharp edges (FeatureFillet3)
        public Dictionary<string, object> AddFillet(
            double radiusMm,
            List<double[]> edgeCoordinatesMm,
            bool selectAllSharpEdges,
            string featureName = null)
        {
            Logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "AddFillet called: radiusMm={0}, coordCount={1}, selectAllSharp={2}",
                radiusMm, edgeCoordinatesMm != null ? edgeCoordinatesMm.Count : 0, selectAllSharpEdges));

            if (double.IsNaN(radiusMm) || double.IsInfinity(radiusMm) || radiusMm <= 0.0)
            {
                throw new ArgumentException("Radyus yaricapi (radius_mm) 0'dan buyuk sonlu bir sayi olmalidir.");
            }

            bool hasCoords = edgeCoordinatesMm != null && edgeCoordinatesMm.Count > 0;
            if (!hasCoords && !selectAllSharpEdges)
            {
                throw new ArgumentException("Radyus uygulanacak kenarlar icin edge_coordinates listesi verin veya select_all_sharp_edges=true kullanin.");
            }

            CadHudOverlay.UpdateStatus(
                "ÇİZİYOR",
                "Kenar radyüsü (Fillet) uygulanıyor...",
                string.Format(CultureInfo.InvariantCulture, "Yarıçap: R={0:0.##} mm", radiusMm),
                75);

            ISldWorks app = GetConnectedApp(false, true);
            IModelDoc2 doc = (IModelDoc2)app.ActiveDoc;
            if (doc == null)
            {
                throw new InvalidOperationException("Aktif bir SolidWorks belgesi yok.");
            }
            if (doc.GetType() != (int)swDocumentTypes_e.swDocPART)
            {
                throw new InvalidOperationException("Aktif belge bir Parca (Part) belgesi degil.");
            }

            if (doc.SketchManager.ActiveSketch != null)
            {
                doc.SketchManager.InsertSketch(true);
            }

            List<EdgeCandidate> candidates = CollectBodyEdgeCandidates(doc, !hasCoords || selectAllSharpEdges);
            if (candidates.Count == 0)
            {
                throw new InvalidOperationException("Aktif parcada yuvarlatilabilecek kati govde kenari (IEdge) bulunamadi.");
            }

            ISelectionMgr selMgr = (ISelectionMgr)doc.SelectionManager;
            SelectData selData = selMgr.CreateSelectData();
            if (selData != null) selData.Mark = 1;

            List<Dictionary<string, object>> matchedEdges;
            List<EdgeCandidate> chosenEdges;
            IFeature filletFeat = null;

            IFeatureManager featMgr;
            IModelView modView;
            FreezeViewportAndTree(doc, out featMgr, out modView);
            try
            {
                SelectEdgesForFeature(doc, selMgr, selData, candidates, edgeCoordinatesMm, selectAllSharpEdges, out matchedEdges, out chosenEdges);

                double radiusM = MmToMeters(radiusMm);
                int[] optionCandidates = new int[]
                {
                    (int)swFeatureFilletOptions_e.swFeatureFilletUniformRadius | (int)swFeatureFilletOptions_e.swFeatureFilletPropagate,
                    (int)swFeatureFilletOptions_e.swFeatureFilletPropagate,
                    0
                };

                for (int attempt = 0; attempt < optionCandidates.Length; attempt++)
                {
                    if (attempt > 0)
                    {
                        ReselectEdgeCandidates(doc, chosenEdges, selData);
                    }
                    object featObj = doc.FeatureManager.FeatureFillet3(
                        optionCandidates[attempt],
                        radiusM,
                        0.0,
                        0.0,
                        (int)swFeatureFilletType_e.swFeatureFilletType_Simple,
                        (int)swFilletOverFlowType_e.swFilletOverFlowType_Default,
                        (int)swFeatureFilletProfileType_e.swFeatureFilletCircular,
                        null,
                        null,
                        null,
                        null,
                        null,
                        null,
                        null);
                    filletFeat = featObj as IFeature;
                    if (filletFeat != null) break;
                }

                if (filletFeat == null)
                {
                    doc.ClearSelection2(true);
                    throw new InvalidOperationException(
                        string.Format(CultureInfo.InvariantCulture,
                            "Radyus (FeatureFillet3) olusturulamadi (R={0} mm, secilen kenar={1}). Yaricap komsu yuzey/kenar geometrisi icin fazla buyuk olabilir.",
                            radiusMm, chosenEdges.Count));
                }

                if (!string.IsNullOrWhiteSpace(featureName))
                {
                    try { filletFeat.Name = featureName.Trim(); } catch { }
                }

                doc.ClearSelection2(true);
            }
            finally
            {
                RestoreViewportAndTree(featMgr, modView);
            }

            doc.ViewZoomtofit2();

            bool isWarning = false;
            int errCode = 0;
            try { errCode = filletFeat.GetErrorCode2(out isWarning); } catch { }

            List<Dictionary<string, object>> rebuildErrors = CollectRebuildErrors(doc);
            bool healthy = (errCode == 0) && (rebuildErrors.Count == 0);

            var result = new Dictionary<string, object>();
            result["success"] = healthy;
            result["status"] = healthy ? "Basarili" : "Sorunlu";
            result["feature_name"] = filletFeat.Name;
            result["feature_type"] = filletFeat.GetTypeName2();
            result["radius_mm"] = radiusMm;
            result["edges_selected"] = chosenEdges.Count;
            result["select_all_sharp_edges"] = selectAllSharpEdges;
            result["matched_edges"] = matchedEdges;
            result["rebuild_healthy"] = healthy;
            result["error_code"] = errCode;
            result["is_warning"] = isWarning;
            if (rebuildErrors.Count > 0)
            {
                result["rebuild_errors"] = rebuildErrors;
            }
            result["geometry_summary"] = GetSolidGeometrySummary(doc);

            Logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "Added fillet '{0}' (R={1} mm, edges={2}): healthy={3}, errCode={4}",
                filletFeat.Name, radiusMm, chosenEdges.Count, healthy, errCode));
            return result;
        }

        // 5d. Add angle-distance chamfer to B-Rep edges selected by midpoint or sharp edges (InsertFeatureChamfer)
        public Dictionary<string, object> AddChamfer(
            double distanceMm,
            double angleDeg,
            List<double[]> edgeCoordinatesMm,
            bool selectAllSharpEdges,
            bool flipDirection)
        {
            Logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "AddChamfer called: distanceMm={0}, angleDeg={1}, coordCount={2}, selectAllSharp={3}, flip={4}",
                distanceMm, angleDeg, edgeCoordinatesMm != null ? edgeCoordinatesMm.Count : 0, selectAllSharpEdges, flipDirection));

            if (double.IsNaN(distanceMm) || double.IsInfinity(distanceMm) || distanceMm <= 0.0)
            {
                throw new ArgumentException("Pah mesafesi (distance_mm) 0'dan buyuk sonlu bir sayi olmalidir.");
            }
            if (double.IsNaN(angleDeg) || double.IsInfinity(angleDeg) || angleDeg <= 0.0 || angleDeg >= 90.0)
            {
                throw new ArgumentException("Pah acisi (angle_deg) (0, 90) derece araliginda olmalidir (varsayilan: 45.0).");
            }

            bool hasCoords = edgeCoordinatesMm != null && edgeCoordinatesMm.Count > 0;
            if (!hasCoords && !selectAllSharpEdges)
            {
                throw new ArgumentException("Pah kirilacak kenarlar icin edge_coordinates listesi verin veya select_all_sharp_edges=true kullanin.");
            }

            CadHudOverlay.UpdateStatus(
                "ÇİZİYOR",
                "Kenar pahı (Chamfer) uygulanıyor...",
                string.Format(CultureInfo.InvariantCulture, "{0:0.##} mm × {1:0.#}°", distanceMm, angleDeg),
                75);

            ISldWorks app = GetConnectedApp(false, true);
            IModelDoc2 doc = (IModelDoc2)app.ActiveDoc;
            if (doc == null)
            {
                throw new InvalidOperationException("Aktif bir SolidWorks belgesi yok.");
            }
            if (doc.GetType() != (int)swDocumentTypes_e.swDocPART)
            {
                throw new InvalidOperationException("Aktif belge bir Parca (Part) belgesi degil.");
            }

            if (doc.SketchManager.ActiveSketch != null)
            {
                doc.SketchManager.InsertSketch(true);
            }

            List<EdgeCandidate> candidates = CollectBodyEdgeCandidates(doc, !hasCoords || selectAllSharpEdges);
            if (candidates.Count == 0)
            {
                throw new InvalidOperationException("Aktif parcada pah kirilabilecek kati govde kenari (IEdge) bulunamadi.");
            }

            ISelectionMgr selMgr = (ISelectionMgr)doc.SelectionManager;
            SelectData selData = selMgr.CreateSelectData();
            if (selData != null) selData.Mark = 1;

            List<Dictionary<string, object>> matchedEdges;
            List<EdgeCandidate> chosenEdges;
            IFeature chamferFeat = null;

            IFeatureManager featMgr;
            IModelView modView;
            FreezeViewportAndTree(doc, out featMgr, out modView);
            try
            {
                SelectEdgesForFeature(doc, selMgr, selData, candidates, edgeCoordinatesMm, selectAllSharpEdges, out matchedEdges, out chosenEdges);

                int baseOpts = (int)swFeatureChamferOption_e.swFeatureChamferTangentPropagation
                    | (int)swFeatureChamferOption_e.swFeatureChamferKeepFeature;
                if (flipDirection) baseOpts |= (int)swFeatureChamferOption_e.swFeatureChamferFlipDirection;
                int plainOpts = flipDirection ? (int)swFeatureChamferOption_e.swFeatureChamferFlipDirection : 0;

                double widthM = MmToMeters(distanceMm);
                double angleRad = angleDeg * Math.PI / 180.0;

                int[] optionCandidates = new int[] { baseOpts, plainOpts };
                for (int attempt = 0; attempt < optionCandidates.Length; attempt++)
                {
                    if (attempt > 0)
                    {
                        ReselectEdgeCandidates(doc, chosenEdges, selData);
                    }
                    chamferFeat = doc.FeatureManager.InsertFeatureChamfer(
                        optionCandidates[attempt],
                        (int)swChamferType_e.swChamferAngleDistance,
                        widthM,
                        angleRad,
                        0.0,
                        0.0,
                        0.0,
                        0.0);
                    if (chamferFeat != null) break;
                }

                if (chamferFeat == null)
                {
                    doc.ClearSelection2(true);
                    throw new InvalidOperationException(
                        string.Format(CultureInfo.InvariantCulture,
                            "Pah (InsertFeatureChamfer) olusturulamadi (D={0} mm, A={1} deg, secilen kenar={2}).",
                            distanceMm, angleDeg, chosenEdges.Count));
                }

                doc.ClearSelection2(true);
            }
            finally
            {
                RestoreViewportAndTree(featMgr, modView);
            }

            doc.ViewZoomtofit2();

            bool isWarning = false;
            int errCode = 0;
            try { errCode = chamferFeat.GetErrorCode2(out isWarning); } catch { }

            List<Dictionary<string, object>> rebuildErrors = CollectRebuildErrors(doc);
            bool healthy = (errCode == 0) && (rebuildErrors.Count == 0);

            var result = new Dictionary<string, object>();
            result["success"] = healthy;
            result["status"] = healthy ? "Basarili" : "Sorunlu";
            result["feature_name"] = chamferFeat.Name;
            result["feature_type"] = chamferFeat.GetTypeName2();
            result["distance_mm"] = distanceMm;
            result["angle_deg"] = angleDeg;
            result["flip_direction"] = flipDirection;
            result["edges_selected"] = chosenEdges.Count;
            result["select_all_sharp_edges"] = selectAllSharpEdges;
            result["matched_edges"] = matchedEdges;
            result["rebuild_healthy"] = healthy;
            result["error_code"] = errCode;
            result["is_warning"] = isWarning;
            if (rebuildErrors.Count > 0)
            {
                result["rebuild_errors"] = rebuildErrors;
            }
            result["geometry_summary"] = GetSolidGeometrySummary(doc);

            Logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "Added chamfer '{0}' ({1} mm x {2} deg, edges={3}): healthy={4}, errCode={5}",
                chamferFeat.Name, distanceMm, angleDeg, chosenEdges.Count, healthy, errCode));
            return result;
        }

        // 5e. Create offset or angled Reference Plane (FeatureManager.InsertRefPlane)
        public Dictionary<string, object> CreateReferencePlane(
            string basePlane,
            double offsetMm,
            double angleDeg,
            string axisName,
            bool flip,
            string planeName)
        {
            Logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "CreateReferencePlane called: base={0}, offsetMm={1}, angleDeg={2}, axis={3}, flip={4}, name={5}",
                basePlane, offsetMm, angleDeg, axisName ?? "", flip, planeName ?? ""));

            if (double.IsNaN(offsetMm) || double.IsInfinity(offsetMm) || double.IsNaN(angleDeg) || double.IsInfinity(angleDeg))
            {
                throw new ArgumentException("offset_mm ve angle_deg gecerli sonlu sayilar olmalidir.");
            }

            bool isAngleMode = Math.Abs(angleDeg) > 1e-6;
            if (isAngleMode && string.IsNullOrWhiteSpace(axisName))
            {
                throw new ArgumentException("Acili referans duzlemi (angle_deg != 0) olusturmak icin bir eksen veya kenar (axis_name) belirtilmelidir.");
            }

            CadHudOverlay.UpdateStatus(
                "ÇİZİYOR",
                "Referans düzlemi oluşturuluyor...",
                isAngleMode
                    ? string.Format(CultureInfo.InvariantCulture, "{0} | Açı: {1:0.#}° ({2})", string.IsNullOrWhiteSpace(basePlane) ? "Front" : basePlane, angleDeg, axisName)
                    : string.Format(CultureInfo.InvariantCulture, "{0} | Ofset: {1:0.##} mm", string.IsNullOrWhiteSpace(basePlane) ? "Front" : basePlane, offsetMm),
                50);

            ISldWorks app = GetConnectedApp(false, true);
            IModelDoc2 doc = (IModelDoc2)app.ActiveDoc;
            if (doc == null)
            {
                throw new InvalidOperationException("Aktif bir SolidWorks belgesi yok.");
            }

            if (doc.SketchManager.ActiveSketch != null)
            {
                doc.SketchManager.InsertSketch(true);
            }

            string baseReq = string.IsNullOrWhiteSpace(basePlane) ? "Front" : basePlane.Trim();
            string resolvedBaseName;
            bool allowFb = IsCanonicalPlaneAlias(baseReq);
            IFeature baseFeat = FindReferencePlane(doc, baseReq, out resolvedBaseName, allowFb);
            if (baseFeat == null)
            {
                throw new InvalidOperationException("Temel referans duzlemi bulunamadi: " + baseReq);
            }

            IFeature createdPlane = null;
            string resolvedAxisDesc = "";
            IFeatureManager featMgr;
            IModelView modView;
            FreezeViewportAndTree(doc, out featMgr, out modView);
            try
            {
                doc.ClearSelection2(true);
                if (!baseFeat.Select2(false, 0))
                {
                    throw new InvalidOperationException("Temel duzlem secilemedi: " + resolvedBaseName);
                }

                if (isAngleMode)
                {
                    if (!SelectAxisOrDirectionForFeature(doc, axisName, 1, false, out resolvedAxisDesc))
                    {
                        doc.ClearSelection2(true);
                        throw new InvalidOperationException("Acili duzlem icin eksen/kenar secilemedi: " + axisName);
                    }

                    bool flipEff = flip ^ (angleDeg < 0.0);
                    int c1 = (int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_Angle;
                    if (flipEff) c1 |= (int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_OptionFlip;
                    int c2 = (int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_Coincident;
                    double angleRad = Math.Abs(angleDeg) * Math.PI / 180.0;

                    createdPlane = doc.FeatureManager.InsertRefPlane(c1, angleRad, c2, 0.0, 0, 0.0) as IFeature;
                    if (createdPlane == null)
                    {
                        doc.ClearSelection2(true);
                        baseFeat.Select2(false, 0);
                        SelectAxisOrDirectionForFeature(doc, axisName, 0, false, out resolvedAxisDesc);
                        createdPlane = doc.FeatureManager.InsertRefPlane(c1, angleRad, c2, 0.0, 0, 0.0) as IFeature;
                    }
                }
                else
                {
                    bool flipEff = flip ^ (offsetMm < 0.0);
                    int c1 = Math.Abs(offsetMm) < 1e-6
                        ? (int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_Coincident
                        : (int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_Distance;
                    if (flipEff && Math.Abs(offsetMm) >= 1e-6)
                    {
                        c1 |= (int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_OptionFlip;
                    }
                    double offsetM = MmToMeters(Math.Abs(offsetMm));
                    createdPlane = doc.FeatureManager.InsertRefPlane(c1, offsetM, 0, 0.0, 0, 0.0) as IFeature;
                }

                if (createdPlane == null)
                {
                    doc.ClearSelection2(true);
                    throw new InvalidOperationException("Yeni referans duzlemi (InsertRefPlane) olusturulamadi.");
                }

                if (!string.IsNullOrWhiteSpace(planeName))
                {
                    try { createdPlane.Name = planeName.Trim(); } catch { }
                }

                doc.ClearSelection2(true);
            }
            finally
            {
                RestoreViewportAndTree(featMgr, modView);
            }

            doc.ViewZoomtofit2();

            bool isWarning = false;
            int errCode = 0;
            try { errCode = createdPlane.GetErrorCode2(out isWarning); } catch { }

            var result = new Dictionary<string, object>();
            result["success"] = errCode == 0;
            result["status"] = errCode == 0 ? "Basarili" : "Sorunlu";
            result["plane_name"] = createdPlane.Name;
            result["feature_name"] = createdPlane.Name;
            result["feature_type"] = createdPlane.GetTypeName2();
            result["base_plane"] = resolvedBaseName;
            result["offset_mm"] = offsetMm;
            result["angle_deg"] = angleDeg;
            if (!string.IsNullOrEmpty(resolvedAxisDesc))
            {
                result["axis_used"] = resolvedAxisDesc;
            }
            result["flip"] = flip;
            PopulatePlanePoseInfo(app, createdPlane, result);
            result["rebuild_healthy"] = errCode == 0;
            result["error_code"] = errCode;
            result["is_warning"] = isWarning;

            Logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "Created RefPlane '{0}' from '{1}' (offset={2}mm, angle={3}deg): healthy={4}",
                createdPlane.Name, resolvedBaseName, offsetMm, angleDeg, errCode == 0));
            return result;
        }

        // 5f. Linear or circular feature pattern (FeatureLinearPattern4 / FeatureCircularPattern4)
        public Dictionary<string, object> PatternFeature(
            string patternType,
            string featureName,
            string directionAxis,
            double spacingMm,
            int count,
            string axisName,
            double angleDeg,
            bool equalSpacing,
            bool flipDirection,
            bool geometryPattern)
        {
            Logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "PatternFeature called: type={0}, feat={1}, dir={2}, spacing={3}, count={4}, axis={5}, angle={6}, equal={7}",
                patternType ?? "<auto>", featureName, directionAxis ?? "", spacingMm, count, axisName ?? "", angleDeg, equalSpacing));

            if (string.IsNullOrWhiteSpace(featureName))
            {
                throw new ArgumentException("Cogaltilacak unsur adi (feature_name) belirtilmelidir.");
            }
            if (count < 2)
            {
                throw new ArgumentException("Cogaltma adedi (count) en az 2 olmalidir.");
            }

            string normType = (patternType ?? "").Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(normType))
            {
                normType = (!string.IsNullOrWhiteSpace(axisName) || (Math.Abs(angleDeg) > 1e-6 && spacingMm <= 0.0))
                    ? "circular"
                    : "linear";
            }
            if (normType != "linear" && normType != "circular")
            {
                throw new ArgumentException("Gecersiz pattern_type: '" + patternType + "'. Desteklenenler: 'linear', 'circular'.");
            }

            if (normType == "linear")
            {
                if (double.IsNaN(spacingMm) || double.IsInfinity(spacingMm) || spacingMm <= 0.0)
                {
                    throw new ArgumentException("Dogrusal cogaltma icin spacing_mm 0'dan buyuk olmalidir.");
                }
                if (string.IsNullOrWhiteSpace(directionAxis))
                {
                    throw new ArgumentException("Dogrusal cogaltma icin direction_axis belirtilmelidir (orn: 'X', 'Y', 'Axis1' veya 'Edge...').");
                }
            }
            else
            {
                if (double.IsNaN(angleDeg) || double.IsInfinity(angleDeg) || Math.Abs(angleDeg) < 1e-6 || Math.Abs(angleDeg) > 360.0 + 1e-6)
                {
                    throw new ArgumentException("Dairesel cogaltma icin angle_deg (0, 360] derece araliginda olmalidir.");
                }
            }

            CadHudOverlay.UpdateStatus(
                "ÇİZİYOR",
                normType == "linear" ? "Doğrusal çoğaltma (Linear Pattern)..." : "Dairesel çoğaltma (Circular Pattern)...",
                string.Format(CultureInfo.InvariantCulture, "{0} | Adet: {1}", featureName.Trim(), count),
                75);

            ISldWorks app = GetConnectedApp(false, true);
            IModelDoc2 doc = (IModelDoc2)app.ActiveDoc;
            if (doc == null || doc.GetType() != (int)swDocumentTypes_e.swDocPART)
            {
                throw new InvalidOperationException("Cogaltma icin aktif bir Parca (Part) belgesi gereklidir.");
            }

            if (doc.SketchManager.ActiveSketch != null)
            {
                doc.SketchManager.InsertSketch(true);
            }

            IFeature seedFeat = FindFeatureByName(doc, featureName.Trim());
            if (seedFeat == null)
            {
                throw new InvalidOperationException("Cogaltilacak unsur bulunamadi: " + featureName);
            }

            IFeature patFeat = null;
            string resolvedRefDesc = "";
            IFeatureManager featMgr;
            IModelView modView;
            FreezeViewportAndTree(doc, out featMgr, out modView);
            try
            {
                if (normType == "linear")
                {
                    double spacingM = MmToMeters(spacingMm);
                    bool[] geomTries = geometryPattern ? new bool[] { true, false } : new bool[] { false, true };
                    foreach (bool tryGeom in geomTries)
                    {
                        doc.ClearSelection2(true);
                        if (!SelectAxisOrDirectionForFeature(doc, directionAxis, 1, true, out resolvedRefDesc))
                        {
                            doc.ClearSelection2(true);
                            throw new InvalidOperationException("Dogrusal cogaltma yonu (direction_axis) secilemedi: " + directionAxis);
                        }
                        if (!seedFeat.Select2(true, 4))
                        {
                            doc.ClearSelection2(true);
                            throw new InvalidOperationException("Cogaltilacak unsur secilemedi: " + seedFeat.Name);
                        }

                        patFeat = doc.FeatureManager.FeatureLinearPattern4(
                            count,
                            spacingM,
                            1,
                            0.0,
                            flipDirection,
                            false,
                            "NULL",
                            "NULL",
                            tryGeom,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            0.0,
                            0.0);
                        if (patFeat != null) break;
                    }
                }
                else
                {
                    bool effFlip = flipDirection ^ (angleDeg < 0.0);
                    double angleRad = Math.Min(Math.Abs(angleDeg), 360.0) * Math.PI / 180.0;
                    bool[] geomTries = geometryPattern ? new bool[] { true, false } : new bool[] { false, true };
                    foreach (bool tryGeom in geomTries)
                    {
                        doc.ClearSelection2(true);
                        if (!SelectAxisOrDirectionForFeature(doc, axisName, 1, false, out resolvedRefDesc))
                        {
                            doc.ClearSelection2(true);
                            throw new InvalidOperationException(
                                string.IsNullOrWhiteSpace(axisName)
                                    ? "Dairesel cogaltma ekseni otomatik bulunamadi. Bir axis_name belirtin."
                                    : "Dairesel cogaltma ekseni (axis_name) secilemedi: " + axisName);
                        }
                        if (!seedFeat.Select2(true, 4))
                        {
                            doc.ClearSelection2(true);
                            throw new InvalidOperationException("Cogaltilacak unsur secilemedi: " + seedFeat.Name);
                        }

                        patFeat = doc.FeatureManager.FeatureCircularPattern4(
                            count,
                            angleRad,
                            effFlip,
                            "NULL",
                            tryGeom,
                            equalSpacing,
                            false);
                        if (patFeat != null) break;
                    }
                }

                if (patFeat == null)
                {
                    doc.ClearSelection2(true);
                    throw new InvalidOperationException(
                        string.Format(CultureInfo.InvariantCulture,
                            "Cogaltma ({0}) basarisiz oldu (feature='{1}', ref='{2}', count={3}).",
                            normType, seedFeat.Name, resolvedRefDesc, count));
                }

                doc.ClearSelection2(true);
            }
            finally
            {
                RestoreViewportAndTree(featMgr, modView);
            }

            doc.ViewZoomtofit2();

            bool isWarning = false;
            int errCode = 0;
            try { errCode = patFeat.GetErrorCode2(out isWarning); } catch { }

            List<Dictionary<string, object>> rebuildErrors = CollectRebuildErrors(doc);
            bool healthy = (errCode == 0) && (rebuildErrors.Count == 0);

            var result = new Dictionary<string, object>();
            result["success"] = healthy;
            result["status"] = healthy ? "Basarili" : "Sorunlu";
            result["pattern_type"] = normType;
            result["feature_name"] = patFeat.Name;
            result["feature_type"] = patFeat.GetTypeName2();
            result["seed_feature"] = seedFeat.Name;
            result["reference_used"] = resolvedRefDesc;
            result["count"] = count;
            if (normType == "linear")
            {
                result["spacing_mm"] = spacingMm;
            }
            else
            {
                result["angle_deg"] = angleDeg;
                result["equal_spacing"] = equalSpacing;
            }
            result["rebuild_healthy"] = healthy;
            result["error_code"] = errCode;
            result["is_warning"] = isWarning;
            if (rebuildErrors.Count > 0) result["rebuild_errors"] = rebuildErrors;
            result["geometry_summary"] = GetSolidGeometrySummary(doc);

            Logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "PatternFeature '{0}' ({1}, seed='{2}', count={3}): healthy={4}",
                patFeat.Name, normType, seedFeat.Name, count, healthy));
            return result;
        }

        // 5g. Loft between ordered profile sketches (InsertProtrusionBlend2)
        public Dictionary<string, object> LoftSections(
            List<string> sketchNames,
            bool merge,
            bool closed,
            bool keepTangency,
            List<string> guideCurves,
            string featureName = null)
        {
            Logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "LoftSections called: sections={0}, merge={1}, closed={2}, tangency={3}",
                sketchNames != null ? sketchNames.Count : 0, merge, closed, keepTangency));

            if (sketchNames == null || sketchNames.Count < 2)
            {
                throw new ArgumentException("Loft icin en az 2 sirali eskiz adi (sketch_names) belirtilmelidir.");
            }

            CadHudOverlay.UpdateStatus(
                "ÇİZİYOR",
                "Kesitler arası geçiş (Loft) oluşturuluyor...",
                string.Format(CultureInfo.InvariantCulture, "{0} kesit | Merge: {1}", sketchNames.Count, merge),
                70);

            ISldWorks app = GetConnectedApp(false, true);
            IModelDoc2 doc = (IModelDoc2)app.ActiveDoc;
            if (doc == null || doc.GetType() != (int)swDocumentTypes_e.swDocPART)
            {
                throw new InvalidOperationException("Loft icin aktif bir Parca (Part) belgesi gereklidir.");
            }

            if (doc.SketchManager.ActiveSketch != null)
            {
                doc.SketchManager.InsertSketch(true);
            }

            var profileFeats = new List<IFeature>();
            var resolvedProfiles = new List<string>();
            foreach (string rawName in sketchNames)
            {
                if (string.IsNullOrWhiteSpace(rawName)) continue;
                IFeature sk = FindLastSketchFeature(doc, rawName.Trim());
                if (sk == null)
                {
                    throw new InvalidOperationException("Loft kesit eskizi bulunamadi: " + rawName);
                }
                profileFeats.Add(sk);
                resolvedProfiles.Add(sk.Name);
            }
            if (profileFeats.Count < 2)
            {
                throw new ArgumentException("Loft icin en az 2 gecerli eskiz gereklidir.");
            }

            var guideFeats = new List<IFeature>();
            if (guideCurves != null)
            {
                foreach (string gName in guideCurves)
                {
                    if (string.IsNullOrWhiteSpace(gName)) continue;
                    IFeature gf = FindLastSketchFeature(doc, gName.Trim());
                    if (gf == null)
                    {
                        throw new InvalidOperationException("Loft kilavuz egrisi eskizi bulunamadi: " + gName);
                    }
                    guideFeats.Add(gf);
                }
            }

            IFeature loftFeat = null;
            IFeatureManager featMgr;
            IModelView modView;
            FreezeViewportAndTree(doc, out featMgr, out modView);
            try
            {
                doc.ClearSelection2(true);
                for (int i = 0; i < profileFeats.Count; i++)
                {
                    if (!profileFeats[i].Select2(i > 0, 1))
                    {
                        doc.ClearSelection2(true);
                        throw new InvalidOperationException("Loft kesiti secilemedi: " + profileFeats[i].Name);
                    }
                }
                foreach (IFeature gf in guideFeats)
                {
                    if (!gf.Select2(true, 2))
                    {
                        doc.ClearSelection2(true);
                        throw new InvalidOperationException("Loft kilavuz egrisi secilemedi: " + gf.Name);
                    }
                }

                loftFeat = doc.FeatureManager.InsertProtrusionBlend2(
                    closed,
                    keepTangency,
                    false,
                    1.0,
                    0,
                    0,
                    1.0,
                    1.0,
                    true,
                    true,
                    false,
                    0.0,
                    0.0,
                    0,
                    merge,
                    true,
                    true,
                    0);

                if (loftFeat == null)
                {
                    doc.ClearSelection2(true);
                    throw new InvalidOperationException(
                        "Loft (InsertProtrusionBlend2) olusturulamadi. Kesit eskizlerinin farkli duzlemlerde ve uyumlu kapali profiller oldugundan emin olun.");
                }

                if (!string.IsNullOrWhiteSpace(featureName))
                {
                    try { loftFeat.Name = featureName.Trim(); } catch { }
                }

                doc.ClearSelection2(true);
            }
            finally
            {
                RestoreViewportAndTree(featMgr, modView);
            }

            doc.ViewZoomtofit2();

            bool isWarning = false;
            int errCode = 0;
            try { errCode = loftFeat.GetErrorCode2(out isWarning); } catch { }

            List<Dictionary<string, object>> rebuildErrors = CollectRebuildErrors(doc);
            bool healthy = (errCode == 0) && (rebuildErrors.Count == 0);

            var result = new Dictionary<string, object>();
            result["success"] = healthy;
            result["status"] = healthy ? "Basarili" : "Sorunlu";
            result["feature_name"] = loftFeat.Name;
            result["feature_type"] = loftFeat.GetTypeName2();
            result["sketch_names"] = resolvedProfiles;
            result["merge"] = merge;
            result["closed"] = closed;
            result["keep_tangency"] = keepTangency;
            result["rebuild_healthy"] = healthy;
            result["error_code"] = errCode;
            result["is_warning"] = isWarning;
            if (rebuildErrors.Count > 0) result["rebuild_errors"] = rebuildErrors;
            result["geometry_summary"] = GetSolidGeometrySummary(doc);

            Logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "Created loft '{0}' across {1} sections (merge={2}): healthy={3}",
                loftFeat.Name, resolvedProfiles.Count, merge, healthy));
            return result;
        }

        // 5h. Sweep a profile sketch along a path sketch (InsertProtrusionSwept4)
        public Dictionary<string, object> SweepProfile(
            string profileSketch,
            string pathSketch,
            bool merge,
            bool keepTangency,
            double twistAngleDeg,
            string featureName = null)
        {
            Logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "SweepProfile called: profile={0}, path={1}, merge={2}, tangency={3}, twist={4}",
                profileSketch, pathSketch, merge, keepTangency, twistAngleDeg));

            if (string.IsNullOrWhiteSpace(profileSketch) || string.IsNullOrWhiteSpace(pathSketch))
            {
                throw new ArgumentException("Supurme (sweep) icin hem profile_sketch hem path_sketch belirtilmelidir.");
            }
            if (double.IsNaN(twistAngleDeg) || double.IsInfinity(twistAngleDeg))
            {
                throw new ArgumentException("twist_angle_deg sonlu bir sayi olmalidir.");
            }

            CadHudOverlay.UpdateStatus(
                "ÇİZİYOR",
                "Yol boyunca süpürme (Sweep) uygulanıyor...",
                string.Format(CultureInfo.InvariantCulture, "{0} -> {1}", profileSketch.Trim(), pathSketch.Trim()),
                70);

            ISldWorks app = GetConnectedApp(false, true);
            IModelDoc2 doc = (IModelDoc2)app.ActiveDoc;
            if (doc == null || doc.GetType() != (int)swDocumentTypes_e.swDocPART)
            {
                throw new InvalidOperationException("Sweep icin aktif bir Parca (Part) belgesi gereklidir.");
            }

            if (doc.SketchManager.ActiveSketch != null)
            {
                doc.SketchManager.InsertSketch(true);
            }

            IFeature profFeat = FindLastSketchFeature(doc, profileSketch.Trim());
            if (profFeat == null)
            {
                throw new InvalidOperationException("Supurme kesit eskizi (profile_sketch) bulunamadi: " + profileSketch);
            }
            IFeature pathFeat = FindLastSketchFeature(doc, pathSketch.Trim());
            if (pathFeat == null)
            {
                throw new InvalidOperationException("Supurme yol eskizi (path_sketch) bulunamadi: " + pathSketch);
            }

            IFeature sweepFeat = null;
            IFeatureManager featMgr;
            IModelView modView;
            FreezeViewportAndTree(doc, out featMgr, out modView);
            try
            {
                doc.ClearSelection2(true);
                if (!profFeat.Select2(false, 1))
                {
                    doc.ClearSelection2(true);
                    throw new InvalidOperationException("Kesit eskizi secilemedi: " + profFeat.Name);
                }
                if (!pathFeat.Select2(true, 4))
                {
                    doc.ClearSelection2(true);
                    throw new InvalidOperationException("Yol eskizi secilemedi: " + pathFeat.Name);
                }

                double twistRad = twistAngleDeg * Math.PI / 180.0;
                int twistOpt = Math.Abs(twistAngleDeg) > 1e-6
                    ? (int)swTwistControlType_e.swTwistControlConstantTwistAlongPath
                    : (int)swTwistControlType_e.swTwistControlFollowPath;

                sweepFeat = doc.FeatureManager.InsertProtrusionSwept4(
                    false,
                    false,
                    twistOpt,
                    keepTangency,
                    false,
                    (int)swTangencyType_e.swTangencyNone,
                    (int)swTangencyType_e.swTangencyNone,
                    false,
                    0.0,
                    0.0,
                    (int)swThinWallType_e.swThinWallOneDirection,
                    0,
                    merge,
                    true,
                    true,
                    twistRad,
                    true,
                    false,
                    0.0,
                    0);

                if (sweepFeat == null)
                {
                    doc.ClearSelection2(true);
                    throw new InvalidOperationException(
                        string.Format("Sweep (InsertProtrusionSwept4) olusturulamadi (profile='{0}', path='{1}'). Kesitin kapali ve yol ile uyumlu oldugundan emin olun.",
                            profFeat.Name, pathFeat.Name));
                }

                if (!string.IsNullOrWhiteSpace(featureName))
                {
                    try { sweepFeat.Name = featureName.Trim(); } catch { }
                }

                doc.ClearSelection2(true);
            }
            finally
            {
                RestoreViewportAndTree(featMgr, modView);
            }

            doc.ViewZoomtofit2();

            bool isWarning = false;
            int errCode = 0;
            try { errCode = sweepFeat.GetErrorCode2(out isWarning); } catch { }

            List<Dictionary<string, object>> rebuildErrors = CollectRebuildErrors(doc);
            bool healthy = (errCode == 0) && (rebuildErrors.Count == 0);

            var result = new Dictionary<string, object>();
            result["success"] = healthy;
            result["status"] = healthy ? "Basarili" : "Sorunlu";
            result["feature_name"] = sweepFeat.Name;
            result["feature_type"] = sweepFeat.GetTypeName2();
            result["profile_sketch"] = profFeat.Name;
            result["path_sketch"] = pathFeat.Name;
            result["merge"] = merge;
            result["rebuild_healthy"] = healthy;
            result["error_code"] = errCode;
            result["is_warning"] = isWarning;
            if (rebuildErrors.Count > 0) result["rebuild_errors"] = rebuildErrors;
            result["geometry_summary"] = GetSolidGeometrySummary(doc);

            Logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "Created sweep '{0}' (profile='{1}', path='{2}'): healthy={3}",
                sweepFeat.Name, profFeat.Name, pathFeat.Name, healthy));
            return result;
        }

        // 6. Inspect feature tree and report rebuild errors + verify dimensions
        public Dictionary<string, object> InspectFeatureTree(
            bool forceRebuild = false,
            double? expectedWidthXMm = null,
            double? expectedHeightYMm = null,
            double? expectedDepthZMm = null,
            double toleranceMm = 0.05,
            string documentPath = null)
        {
            Stopwatch sw = Stopwatch.StartNew();
            Logger.Info("InspectFeatureTree called (forceRebuild=" + forceRebuild + ").");
            CadHudOverlay.UpdateStatus(
                "DOĞRULANIYOR",
                "Unsur ağacı ve kütle özellikleri denetleniyor...",
                forceRebuild ? "Tam yeniden oluşturma + boyut kontrolü" : "Hızlı unsur ağacı okuma",
                85);
            ISldWorks app = GetConnectedApp(false, true);
            IModelDoc2 doc = ActivateDocumentIfSpecified(app, documentPath, null);
            if (doc == null)
            {
                throw new InvalidOperationException("Aktif bir SolidWorks belgesi yok.");
            }

            if (forceRebuild)
            {
                doc.ForceRebuild3(false);
            }

            var features = new List<Dictionary<string, object>>();
            var rebuildErrors = new List<Dictionary<string, object>>();
            var rebuildWarnings = new List<Dictionary<string, object>>();

            // Internal system folder feature types that are boilerplate in every document
            var systemFeatureTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "FavoriteFolder", "HistoryFolder", "SelectionSetFolder", "SensorFolder",
                "DocsFolder", "DetailCabinet", "SurfaceBodyFolder", "SolidBodyFolder",
                "EnvFolder", "InkMarkupFolder", "CommentsFolder", "LiveSectionFolder",
                "MateGroup", "AmbientLight", "DirectionLight", "CameraFeature"
            };

            IFeature feat = (IFeature)doc.FirstFeature();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            while (feat != null)
            {
                string fName = feat.Name ?? "";
                string fType = feat.GetTypeName2() ?? "";

                if (!visited.Contains(fName + "|" + fType))
                {
                    visited.Add(fName + "|" + fType);

                    bool isWarn = false;
                    int errCode = 0;
                    try { errCode = feat.GetErrorCode2(out isWarn); } catch { }

                    bool isSuppressed = false;
                    try { isSuppressed = feat.IsSuppressed(); } catch { }

                    // Collect feature dimensions
                    var dims = ExtractFeatureDimensions(feat);

                    // Collect sub-features (such as absorbed ProfileFeature sketches under Boss-Extrude)
                    var subFeatures = new List<Dictionary<string, object>>();
                    try
                    {
                        IFeature sub = (IFeature)feat.GetFirstSubFeature();
                        while (sub != null)
                        {
                            var subDict = new Dictionary<string, object>();
                            subDict["name"] = sub.Name;
                            subDict["type"] = sub.GetTypeName2();
                            subDict["dimensions"] = ExtractFeatureDimensions(sub);
                            subFeatures.Add(subDict);
                            sub = (IFeature)sub.GetNextSubFeature();
                        }
                    }
                    catch
                    {
                    }

                    bool isUserOrRefFeature = !systemFeatureTypes.Contains(fType);
                    if (isUserOrRefFeature || errCode != 0)
                    {
                        var fDict = new Dictionary<string, object>();
                        fDict["name"] = fName;
                        fDict["type"] = fType;
                        fDict["suppressed"] = isSuppressed;
                        fDict["status"] = errCode == 0 ? "Basarili" : "Sorunlu";
                        if (errCode != 0)
                        {
                            fDict["error_code"] = errCode;
                            fDict["is_warning"] = isWarn;
                        }
                        if (string.Equals(fType, "RefPlane", StringComparison.OrdinalIgnoreCase))
                        {
                            PopulatePlanePoseInfo(app, feat, fDict, null);
                        }
                        if (string.Equals(fType, "ProfileFeature", StringComparison.OrdinalIgnoreCase))
                        {
                            try
                            {
                                ISketch skObj = feat.GetSpecificFeature2() as ISketch;
                                if (skObj != null)
                                {
                                    int openCnt = 0, closedCnt = 0;
                                    int chk = skObj.CheckFeatureUse((int)swSketchCheckFeatureProfileUsage_e.swSketchCheckFeature_BASEEXTRUDE, ref openCnt, ref closedCnt);
                                    fDict["sketch_check"] = ((swSketchCheckFeatureStatus_e)chk).ToString();
                                    fDict["open_contours"] = openCnt;
                                    fDict["closed_contours"] = closedCnt;
                                    object[] segs = skObj.GetSketchSegments() as object[];
                                    fDict["segment_count"] = segs != null ? segs.Length : 0;
                                }
                            }
                            catch { }
                        }
                        if (dims.Count > 0)
                        {
                            fDict["dimensions"] = dims;
                        }
                        if (subFeatures.Count > 0)
                        {
                            fDict["sub_features"] = subFeatures;
                        }
                        features.Add(fDict);
                    }

                    if (errCode != 0)
                    {
                        var errEntry = new Dictionary<string, object>();
                        errEntry["feature_name"] = fName;
                        errEntry["feature_type"] = fType;
                        errEntry["status"] = "Sorunlu";
                        if (isWarn)
                        {
                            rebuildWarnings.Add(errEntry);
                        }
                        else
                        {
                            rebuildErrors.Add(errEntry);
                        }
                    }
                }

                feat = (IFeature)feat.GetNextFeature();
            }

            var result = new Dictionary<string, object>();
            result["document_title"] = doc.GetTitle();
            result["document_type"] = GetDocTypeName(doc.GetType());
            result["rebuild_healthy"] = rebuildErrors.Count == 0;
            result["status"] = rebuildErrors.Count == 0 ? "Basarili" : "Sorunlu";
            result["feature_count"] = features.Count;
            result["features"] = features;

            if (doc.GetType() == (int)swDocumentTypes_e.swDocPART)
            {
                var geo = GetSolidGeometrySummary(doc);
                result["geometry_summary"] = geo;

                if (expectedWidthXMm.HasValue || expectedHeightYMm.HasValue || expectedDepthZMm.HasValue)
                {
                    double tol = toleranceMm > 0 ? toleranceMm : 0.05;
                    var verification = new Dictionary<string, object>();
                    verification["tolerance_mm"] = tol;

                    double actualX = geo.ContainsKey("exact_size_x_mm") ? Convert.ToDouble(geo["exact_size_x_mm"]) : 0.0;
                    double actualY = geo.ContainsKey("exact_size_y_mm") ? Convert.ToDouble(geo["exact_size_y_mm"]) : 0.0;
                    double actualZ = geo.ContainsKey("exact_size_z_mm") ? Convert.ToDouble(geo["exact_size_z_mm"]) : 0.0;

                    bool allMatch = true;
                    if (expectedWidthXMm.HasValue)
                    {
                        double diffX = Math.Abs(actualX - expectedWidthXMm.Value);
                        bool matchX = diffX <= tol;
                        verification["expected_x_mm"] = expectedWidthXMm.Value;
                        verification["actual_x_mm"] = actualX;
                        verification["diff_x_mm"] = Math.Round(diffX, 4);
                        verification["match_x"] = matchX;
                        if (!matchX) allMatch = false;
                    }
                    if (expectedHeightYMm.HasValue)
                    {
                        double diffY = Math.Abs(actualY - expectedHeightYMm.Value);
                        bool matchY = diffY <= tol;
                        verification["expected_y_mm"] = expectedHeightYMm.Value;
                        verification["actual_y_mm"] = actualY;
                        verification["diff_y_mm"] = Math.Round(diffY, 4);
                        verification["match_y"] = matchY;
                        if (!matchY) allMatch = false;
                    }
                    if (expectedDepthZMm.HasValue)
                    {
                        double diffZ = Math.Abs(actualZ - expectedDepthZMm.Value);
                        bool matchZ = diffZ <= tol;
                        verification["expected_z_mm"] = expectedDepthZMm.Value;
                        verification["actual_z_mm"] = actualZ;
                        verification["diff_z_mm"] = Math.Round(diffZ, 4);
                        verification["match_z"] = matchZ;
                        if (!matchZ) allMatch = false;
                    }

                    verification["dimensions_verified"] = allMatch;
                    result["dimension_verification"] = verification;
                }
            }
            else if (doc.GetType() == (int)swDocumentTypes_e.swDocASSEMBLY)
            {
                IAssemblyDoc assyDoc = doc as IAssemblyDoc;
                if (assyDoc != null)
                {
                    var compsSummary = new List<Dictionary<string, object>>();
                    try
                    {
                        object[] comps = assyDoc.GetComponents(false) as object[];
                        if (comps != null)
                        {
                            foreach (object cObj in comps)
                            {
                                IComponent2 comp = cObj as IComponent2;
                                if (comp == null) continue;
                                var cDict = new Dictionary<string, object>();
                                cDict["component_name"] = comp.Name2;
                                cDict["visible"] = comp.Visible == (int)swComponentVisibilityState_e.swComponentVisible;
                                cDict["is_fixed"] = comp.IsFixed();
                                cDict["bounds_mm"] = ReadComponentBoxMm(comp);
                                compsSummary.Add(cDict);
                            }
                        }
                    }
                    catch { }
                    result["component_count"] = compsSummary.Count;
                    result["components"] = compsSummary;

                    List<Dictionary<string, object>> matesSummary = ReadAssemblyMates(doc);
                    result["mate_count"] = matesSummary.Count;
                    result["mates"] = matesSummary;
                }
            }

            Logger.Info(string.Format("Inspected feature tree for '{0}': features={1}, status=Basarili",
                doc.GetTitle(), features.Count));
            return result;
        }

        // 7. Save document safely without overwriting existing files unless explicitly allowed
        public Dictionary<string, object> SaveDocument(string filePath, bool overwrite)
        {
            Logger.Info(string.Format("SaveDocument called: filePath={0}, overwrite={1}", filePath, overwrite));
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("Kaydedilecek dosya yolu veya adi (file_path) bos olamaz.");
            }
            CadHudOverlay.UpdateStatus(
                "DOĞRULANIYOR",
                "Model diske kaydediliyor...",
                Path.GetFileName(filePath.Trim()),
                95);

            ISldWorks app = GetConnectedApp(false, true);
            IModelDoc2 doc = (IModelDoc2)app.ActiveDoc;
            if (doc == null)
            {
                throw new InvalidOperationException("Kaydedilecek aktif bir SolidWorks belgesi yok.");
            }

            string resolvedPath = filePath.Trim();
            if (!Path.IsPathRooted(resolvedPath))
            {
                resolvedPath = Path.Combine(_defaultOutputDir, resolvedPath);
            }
            resolvedPath = Path.GetFullPath(resolvedPath);

            // Ensure appropriate extension if none supplied
            string ext = Path.GetExtension(resolvedPath);
            if (string.IsNullOrEmpty(ext))
            {
                int docType = doc.GetType();
                if (docType == (int)swDocumentTypes_e.swDocASSEMBLY)
                    resolvedPath += ".SLDASM";
                else if (docType == (int)swDocumentTypes_e.swDocDRAWING)
                    resolvedPath += ".SLDDRW";
                else
                    resolvedPath += ".SLDPRT";
            }

            return ExecuteSaveAs3File(app, doc, resolvedPath, overwrite);
        }

        // 7b. Export active document directly by output_path extension (.step, .x_t, .stl) via SaveAs3
        public Dictionary<string, object> ExportDocument(string outputPath, bool overwrite)
        {
            Logger.Info(string.Format("ExportDocument called: outputPath={0}, overwrite={1}", outputPath, overwrite));
            if (string.IsNullOrWhiteSpace(outputPath))
            {
                throw new ArgumentException("Disa aktarilacak dosya yolu (output_path) bos olamaz.");
            }

            string resolvedPath = outputPath.Trim();
            if (!Path.IsPathRooted(resolvedPath))
            {
                resolvedPath = Path.Combine(_defaultOutputDir, resolvedPath);
            }
            resolvedPath = Path.GetFullPath(resolvedPath);

            string ext = (Path.GetExtension(resolvedPath) ?? "").ToLowerInvariant();
            if (ext != ".step" && ext != ".stp" && ext != ".x_t" && ext != ".x_b" && ext != ".stl" && ext != ".iges" && ext != ".igs")
            {
                throw new ArgumentException("Desteklenmeyen disa aktarim uzantisi: '" + ext + "'. Desteklenen uzantilar: .step, .stp, .x_t, .stl");
            }

            CadHudOverlay.UpdateStatus(
                "DOĞRULANIYOR",
                "Model dışa aktarılıyor...",
                Path.GetFileName(resolvedPath),
                95);

            ISldWorks app = GetConnectedApp(false, true);
            IModelDoc2 doc = (IModelDoc2)app.ActiveDoc;
            if (doc == null)
            {
                throw new InvalidOperationException("Disa aktarilacak aktif bir SolidWorks belgesi yok.");
            }

            if (doc.SketchManager.ActiveSketch != null)
            {
                doc.SketchManager.InsertSketch(true);
            }

            bool isStep = (ext == ".step" || ext == ".stp");
            int prevStepAp = 214;
            bool stepApChanged = false;
            if (isStep)
            {
                try
                {
                    prevStepAp = app.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swStepAP);
                    if (prevStepAp != 214)
                    {
                        app.SetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swStepAP, 214);
                        stepApChanged = true;
                    }
                }
                catch { }
            }

            Dictionary<string, object> res;
            try
            {
                res = ExecuteSaveAs3File(app, doc, resolvedPath, overwrite);
            }
            finally
            {
                if (stepApChanged)
                {
                    try { app.SetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swStepAP, prevStepAp); } catch { }
                }
            }
            res["export_format"] = ext.TrimStart('.').ToUpperInvariant();
            if (isStep) res["step_ap"] = 214;
            return res;
        }

        private Dictionary<string, object> ExecuteSaveAs3File(ISldWorks app, IModelDoc2 doc, string resolvedPath, bool overwrite)
        {
            // Safety rule: Never overwrite existing files unless overwrite=true is explicitly passed
            if (File.Exists(resolvedPath))
            {
                if (!overwrite)
                {
                    throw new InvalidOperationException(
                        string.Format("Guvenlik Kurali: '{0}' dosyasi zaten mevcut. Mevcut CAD dosyalarinin uzerine yazilmasi varsayilan olarak engellenmistir. Farkli bir dosya adi secin veya uzerine yazmak icin overwrite=true belirtin.",
                            resolvedPath));
                }
                try
                {
                    if (!string.Equals(doc.GetPathName(), resolvedPath, StringComparison.OrdinalIgnoreCase))
                    {
                        app.CloseDoc(resolvedPath);
                    }
                    File.Delete(resolvedPath);
                }
                catch (Exception ex)
                {
                    Logger.Warn("Could not delete existing file before overwrite: " + ex.Message);
                }
            }

            string parentDir = Path.GetDirectoryName(resolvedPath);
            if (!string.IsNullOrEmpty(parentDir) && !Directory.Exists(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            int errors = 0;
            int warnings = 0;
            bool saved = doc.Extension.SaveAs3(
                resolvedPath,
                (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                (int)swSaveAsOptions_e.swSaveAsOptions_Silent,
                null,
                null,
                ref errors,
                ref warnings);

            FileInfo fi = new FileInfo(resolvedPath);
            bool existsOnDisk = fi.Exists && fi.Length > 0;

            if (!saved || !existsOnDisk)
            {
                throw new InvalidOperationException(
                    string.Format("Belge kaydedilemedi: '{0}' (SaveAs3={1}, Errors={2}, Warnings={3})",
                        resolvedPath, saved, errors, warnings));
            }

            var result = new Dictionary<string, object>();
            result["success"] = true;
            result["status"] = "Basarili";
            result["saved_path"] = resolvedPath;
            result["file_size_bytes"] = fi.Length;
            result["document_title"] = doc.GetTitle();
            if (warnings != 0) result["warnings"] = warnings;

            Logger.Info(string.Format("Saved document to '{0}' ({1} bytes).", resolvedPath, fi.Length));
            return result;
        }

        // 7b. Create a closed or open analytical polygon/fillet-arc sketch (no splines)
        public Dictionary<string, object> CreatePolygonSketch(
            string planeName,
            List<double[]> pointsMm,
            bool closed)
        {
            Logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "CreatePolygonSketch called: plane={0}, points={1}, closed={2}",
                planeName,
                pointsMm != null ? pointsMm.Count : 0,
                closed));

            if (pointsMm == null || pointsMm.Count < (closed ? 3 : 2))
            {
                throw new ArgumentException(closed
                    ? "Kapali poligon cizimi icin en az 3 nokta ([x_mm, y_mm, fillet_radius_mm]) gereklidir."
                    : "Acik poligon cizimi icin en az 2 nokta ([x_mm, y_mm, fillet_radius_mm]) gereklidir.");
            }

            // Strip duplicate closing vertex if caller repeated first point at end
            var cleanPts = new List<double[]>(pointsMm);
            if (closed && cleanPts.Count >= 2)
            {
                double[] first = cleanPts[0];
                double[] last = cleanPts[cleanPts.Count - 1];
                double dx = last[0] - first[0];
                double dy = last[1] - first[1];
                if (Math.Sqrt(dx * dx + dy * dy) < 1e-4)
                {
                    cleanPts.RemoveAt(cleanPts.Count - 1);
                }
            }

            if (cleanPts.Count < (closed ? 3 : 2))
            {
                throw new ArgumentException("Gecerli benzersiz nokta sayisi yetersiz.");
            }

            CadHudOverlay.UpdateStatus(
                "ÇİZİYOR",
                "Eskiz (Sketch) oluşturuluyor...",
                string.Format(CultureInfo.InvariantCulture, "{0} düzleminde {1} noktalı profil çiziliyor", string.IsNullOrWhiteSpace(planeName) ? "Front" : planeName, cleanPts.Count),
                40);

            ISldWorks app = GetConnectedApp(false, true);
            IModelDoc2 doc = (IModelDoc2)app.ActiveDoc;
            if (doc == null)
            {
                throw new InvalidOperationException("Aktif bir SolidWorks belgesi yok. Once create_part_document cagirin.");
            }
            if (doc.GetType() != (int)swDocumentTypes_e.swDocPART)
            {
                throw new InvalidOperationException("Aktif belge bir Parca (Part) belgesi degil.");
            }

            if (doc.SketchManager.ActiveSketch != null)
            {
                Logger.Warn("An active sketch was already open; exiting it before creating polygon sketch.");
                doc.SketchManager.InsertSketch(true);
            }

            doc.ClearSelection2(true);

            string resolvedPlaneName;
            bool allowFallback = string.IsNullOrWhiteSpace(planeName) || IsCanonicalPlaneAlias(planeName);
            IFeature planeFeat = FindReferencePlane(doc, string.IsNullOrWhiteSpace(planeName) ? "Front" : planeName, out resolvedPlaneName, allowFallback);
            if (planeFeat == null)
            {
                throw new InvalidOperationException("Referans duzlemi bulunamadi: " + planeName);
            }
            if (!SelectReferencePlane(doc, planeFeat))
            {
                throw new InvalidOperationException("Referans duzlemi secilemedi: " + resolvedPlaneName);
            }

            bool prevInputDimVal = false;
            try
            {
                prevInputDimVal = app.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate);
                app.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, false);
            }
            catch (Exception ex)
            {
                Logger.Warn("Could not toggle swInputDimValOnCreate: " + ex.Message);
            }

            int n = cleanPts.Count;
            double[][] skPtsM = new double[n][];
            double[] radiiM = new double[n];
            for (int i = 0; i < n; i++)
            {
                double[] p = cleanPts[i];
                if (p == null || p.Length < 2)
                {
                    throw new ArgumentException("Her nokta en az [x_mm, y_mm] icermelidir (index " + i + ").");
                }
                skPtsM[i] = new double[] { MmToMeters(p[0]), MmToMeters(p[1]) };
                radiiM[i] = (p.Length >= 3 && p[2] > 0.0) ? MmToMeters(p[2]) : 0.0;
            }

            int lineCount = 0;
            int arcCount = 0;
            string sketchFeatureName = "";
            string constraintStatusName = "Unknown";

            try
            {
                doc.SketchManager.InsertSketch(true);
                SetSketchDatabaseMode(doc, true);

                DrawAnalyticalSketchContour2D(doc, skPtsM, radiiM, closed, 0.00001, 0.00005, out lineCount, out arcCount);

                SetSketchDatabaseMode(doc, false);

                ISketch activeSk = doc.SketchManager.ActiveSketch;
                if (activeSk != null)
                {
                    constraintStatusName = GetConstrainedStatusName(activeSk.GetConstrainedStatus());
                    IFeature skFeat = activeSk as IFeature;
                    if (skFeat != null)
                    {
                        sketchFeatureName = skFeat.Name;
                    }
                }

                doc.ClearSelection2(true);
                doc.SketchManager.InsertSketch(true);
            }
            finally
            {
                SetSketchDatabaseMode(doc, false);
                try { app.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, prevInputDimVal); } catch { }
            }

            doc.ViewZoomtofit2();

            if (string.IsNullOrEmpty(sketchFeatureName))
            {
                IFeature lastSk = FindLastSketchFeature(doc, null);
                if (lastSk != null)
                {
                    sketchFeatureName = lastSk.Name;
                }
            }

            var result = new Dictionary<string, object>();
            result["success"] = (lineCount + arcCount) > 0;
            result["status"] = (lineCount + arcCount) > 0 ? "Basarili" : "Sorunlu";
            result["sketch_name"] = sketchFeatureName;
            result["plane_used"] = resolvedPlaneName;
            result["closed"] = closed;
            result["point_count"] = n;
            result["line_segment_count"] = lineCount;
            result["arc_segment_count"] = arcCount;
            result["segment_count"] = lineCount + arcCount;
            result["constraint_status"] = constraintStatusName;

            Logger.Info(string.Format("Created analytical polygon sketch '{0}' on '{1}': lines={2}, arcs={3}",
                sketchFeatureName, resolvedPlaneName, lineCount, arcCount));
            CadHudOverlay.UpdateStatus(
                "ÇİZİYOR",
                "Eskiz (Sketch) oluşturuluyor...",
                string.Format(CultureInfo.InvariantCulture, "{0} düzleminde {1} segmentli profili çizildi", resolvedPlaneName, lineCount + arcCount),
                55);
            return result;
        }

        // 7b2. Create analytical sketch on any RefPlane using 3D world model coordinates (mm)
        public Dictionary<string, object> CreateWorldPolygonSketch(
            string planeName,
            List<double[]> points3DMm,
            bool closed,
            string sketchName,
            double[] circleCenterMm,
            double circleDiameterMm,
            double[] centerlineStartMm,
            double[] centerlineEndMm,
            double[] ellipseCenterMm = null,
            double[] ellipseMajorPointMm = null,
            double[] ellipseMinorPointMm = null,
            List<double[]> lines3DMm = null,
            List<double[]> arcs3DMm = null,
            List<List<double[]>> polygons3DMm = null)
        {
            Logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "CreateWorldPolygonSketch called: plane={0}, pts={1}, polygons={2}, closed={3}, circleD={4}",
                planeName ?? "Front", points3DMm != null ? points3DMm.Count : 0, polygons3DMm != null ? polygons3DMm.Count : 0, closed, circleDiameterMm));

            bool hasPoly = points3DMm != null && points3DMm.Count >= (closed ? 3 : 2);
            bool hasPolygons = polygons3DMm != null && polygons3DMm.Count > 0;
            bool hasCircle = circleCenterMm != null && circleCenterMm.Length >= 3 && circleDiameterMm > 0.0;
            bool hasCenterline = centerlineStartMm != null && centerlineStartMm.Length >= 3 && centerlineEndMm != null && centerlineEndMm.Length >= 3;
            bool hasEllipse = ellipseCenterMm != null && ellipseCenterMm.Length >= 3
                && ellipseMajorPointMm != null && ellipseMajorPointMm.Length >= 3
                && ellipseMinorPointMm != null && ellipseMinorPointMm.Length >= 3;
            bool hasLines = lines3DMm != null && lines3DMm.Count > 0;
            bool hasArcs = arcs3DMm != null && arcs3DMm.Count > 0;
            if (!hasPoly && !hasPolygons && !hasCircle && !hasEllipse && !hasLines && !hasArcs)
            {
                throw new ArgumentException("points, polygons, circle_center_mm+circle_diameter_mm, ellipse_* veya lines/arcs parametrelerinden en az biri gereklidir.");
            }

            ISldWorks app = GetConnectedApp(false, true);
            IModelDoc2 doc = (IModelDoc2)app.ActiveDoc;
            if (doc == null || doc.GetType() != (int)swDocumentTypes_e.swDocPART)
            {
                throw new InvalidOperationException("Aktif bir Parca (Part) belgesi yok.");
            }

            if (doc.SketchManager.ActiveSketch != null)
            {
                doc.SketchManager.InsertSketch(true);
            }

            doc.ClearSelection2(true);
            string reqPlane = string.IsNullOrWhiteSpace(planeName) ? "Front" : planeName.Trim();
            string resolvedPlaneName;
            bool allowFb = IsCanonicalPlaneAlias(reqPlane);
            IFeature planeFeat = FindReferencePlane(doc, reqPlane, out resolvedPlaneName, allowFb);
            if (planeFeat == null || !SelectReferencePlane(doc, planeFeat))
            {
                throw new InvalidOperationException("Referans duzlemi bulunamadi veya secilemedi: " + reqPlane);
            }

            bool prevInputDimVal = false;
            try
            {
                prevInputDimVal = app.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate);
                app.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, false);
            }
            catch { }

            int lineCount = 0;
            int arcCount = 0;
            int circleCount = 0;
            int ellipseCount = 0;
            string actualSketchName = "";
            string constraintStatusName = "Unknown";

            try
            {
                doc.SketchManager.InsertSketch(true);
                ISketch activeSk = doc.SketchManager.ActiveSketch as ISketch;
                SetSketchDatabaseMode(doc, true);

                if (hasPoly)
                {
                    var cleanPts = new List<double[]>(points3DMm);
                    if (closed && cleanPts.Count >= 2)
                    {
                        double[] f = cleanPts[0];
                        double[] l = cleanPts[cleanPts.Count - 1];
                        double d = Math.Sqrt(Math.Pow(l[0] - f[0], 2) + Math.Pow(l[1] - f[1], 2) + Math.Pow(l[2] - f[2], 2));
                        if (d < 1e-4) cleanPts.RemoveAt(cleanPts.Count - 1);
                    }

                    int n = cleanPts.Count;
                    double[][] skPtsM = new double[n][];
                    double[] radiiM = new double[n];
                    for (int i = 0; i < n; i++)
                    {
                        double[] p = cleanPts[i];
                        double[] worldM = new double[] { MmToMeters(p[0]), MmToMeters(p[1]), MmToMeters(p[2]) };
                        skPtsM[i] = ModelToSketchPoint(app, activeSk, worldM);
                        radiiM[i] = (p.Length >= 4 && p[3] > 0.0) ? MmToMeters(p[3]) : 0.0;
                    }

                    DrawAnalyticalSketchContour2D(doc, skPtsM, radiiM, closed, 0.00005, 0.0001, out lineCount, out arcCount);
                }

                if (hasPolygons)
                {
                    foreach (List<double[]> polyPts in polygons3DMm)
                    {
                        if (polyPts == null || polyPts.Count < (closed ? 3 : 2)) continue;
                        var cleanPts = new List<double[]>(polyPts);
                        if (closed && cleanPts.Count >= 2)
                        {
                            double[] f = cleanPts[0];
                            double[] l = cleanPts[cleanPts.Count - 1];
                            double d = Math.Sqrt(Math.Pow(l[0] - f[0], 2) + Math.Pow(l[1] - f[1], 2) + Math.Pow(l[2] - f[2], 2));
                            if (d < 1e-4) cleanPts.RemoveAt(cleanPts.Count - 1);
                        }
                        int n = cleanPts.Count;
                        double[][] skPtsM = new double[n][];
                        double[] radiiM = new double[n];
                        for (int i = 0; i < n; i++)
                        {
                            double[] p = cleanPts[i];
                            double[] worldM = new double[] { MmToMeters(p[0]), MmToMeters(p[1]), MmToMeters(p[2]) };
                            skPtsM[i] = ModelToSketchPoint(app, activeSk, worldM);
                            radiiM[i] = (p.Length >= 4 && p[3] > 0.0) ? MmToMeters(p[3]) : 0.0;
                        }
                        int lc, ac;
                        DrawAnalyticalSketchContour2D(doc, skPtsM, radiiM, closed, 0.00005, 0.0001, out lc, out ac);
                        lineCount += lc;
                        arcCount += ac;
                    }
                }

                if (hasCircle)
                {
                    double[] cWorldM = new double[] { MmToMeters(circleCenterMm[0]), MmToMeters(circleCenterMm[1]), MmToMeters(circleCenterMm[2]) };
                    double[] cSk = ModelToSketchPoint(app, activeSk, cWorldM);
                    object cSeg = doc.SketchManager.CreateCircleByRadius(cSk[0], cSk[1], 0.0, MmToMeters(circleDiameterMm * 0.5));
                    if (cSeg != null) circleCount++;
                }

                if (hasEllipse)
                {
                    double[] ec = ModelToSketchPoint(app, activeSk, new double[] { MmToMeters(ellipseCenterMm[0]), MmToMeters(ellipseCenterMm[1]), MmToMeters(ellipseCenterMm[2]) });
                    double[] emaj = ModelToSketchPoint(app, activeSk, new double[] { MmToMeters(ellipseMajorPointMm[0]), MmToMeters(ellipseMajorPointMm[1]), MmToMeters(ellipseMajorPointMm[2]) });
                    double[] emin = ModelToSketchPoint(app, activeSk, new double[] { MmToMeters(ellipseMinorPointMm[0]), MmToMeters(ellipseMinorPointMm[1]), MmToMeters(ellipseMinorPointMm[2]) });
                    double dxMaj = emaj[0] - ec[0], dyMaj = emaj[1] - ec[1];
                    double dxMin = emin[0] - ec[0], dyMin = emin[1] - ec[1];
                    double rMaj = Math.Sqrt(dxMaj * dxMaj + dyMaj * dyMaj);
                    double rMin = Math.Sqrt(dxMin * dxMin + dyMin * dyMin);
                    if (rMin > rMaj)
                    {
                        double[] tmpPt = emaj; emaj = emin; emin = tmpPt;
                        dxMaj = emaj[0] - ec[0]; dyMaj = emaj[1] - ec[1];
                        dxMin = emin[0] - ec[0]; dyMin = emin[1] - ec[1];
                    }
                    // Ensure right-handed (Major - Center) x (Minor - Center) > 0 in sketch space
                    if ((dxMaj * dyMin - dyMaj * dxMin) < 0.0)
                    {
                        emin = new double[] { 2.0 * ec[0] - emin[0], 2.0 * ec[1] - emin[1], 0.0 };
                    }
                    object ellSeg = doc.SketchManager.CreateEllipse(ec[0], ec[1], 0.0, emaj[0], emaj[1], 0.0, emin[0], emin[1], 0.0);
                    if (ellSeg != null) ellipseCount++;
                }

                if (hasLines)
                {
                    foreach (double[] ln in lines3DMm)
                    {
                        if (ln == null || ln.Length < 6) continue;
                        double[] p1 = ModelToSketchPoint(app, activeSk, new double[] { MmToMeters(ln[0]), MmToMeters(ln[1]), MmToMeters(ln[2]) });
                        double[] p2 = ModelToSketchPoint(app, activeSk, new double[] { MmToMeters(ln[3]), MmToMeters(ln[4]), MmToMeters(ln[5]) });
                        object seg = doc.SketchManager.CreateLine(p1[0], p1[1], 0.0, p2[0], p2[1], 0.0);
                        if (seg != null) lineCount++;
                    }
                }

                if (hasArcs)
                {
                    foreach (double[] ar in arcs3DMm)
                    {
                        if (ar == null || ar.Length < 9) continue;
                        double[] ps = ModelToSketchPoint(app, activeSk, new double[] { MmToMeters(ar[0]), MmToMeters(ar[1]), MmToMeters(ar[2]) });
                        double[] pm = ModelToSketchPoint(app, activeSk, new double[] { MmToMeters(ar[3]), MmToMeters(ar[4]), MmToMeters(ar[5]) });
                        double[] pe = ModelToSketchPoint(app, activeSk, new double[] { MmToMeters(ar[6]), MmToMeters(ar[7]), MmToMeters(ar[8]) });
                        // SolidWorks Create3PointArc takes (Start, End, Mid)
                        object seg = doc.SketchManager.Create3PointArc(ps[0], ps[1], 0.0, pe[0], pe[1], 0.0, pm[0], pm[1], 0.0);
                        if (seg != null) arcCount++;
                    }
                }

                if (hasCenterline)
                {
                    double[] s1 = ModelToSketchPoint(app, activeSk, new double[] { MmToMeters(centerlineStartMm[0]), MmToMeters(centerlineStartMm[1]), MmToMeters(centerlineStartMm[2]) });
                    double[] s2 = ModelToSketchPoint(app, activeSk, new double[] { MmToMeters(centerlineEndMm[0]), MmToMeters(centerlineEndMm[1]), MmToMeters(centerlineEndMm[2]) });
                    doc.SketchManager.CreateCenterLine(s1[0], s1[1], 0.0, s2[0], s2[1], 0.0);
                }

                SetSketchDatabaseMode(doc, false);

                if (activeSk != null)
                {
                    constraintStatusName = GetConstrainedStatusName(activeSk.GetConstrainedStatus());
                    IFeature skFeat = activeSk as IFeature;
                    if (skFeat != null)
                    {
                        if (!string.IsNullOrWhiteSpace(sketchName))
                        {
                            try { skFeat.Name = sketchName.Trim(); } catch { }
                        }
                        actualSketchName = skFeat.Name;
                    }
                }

                doc.ClearSelection2(true);
                doc.SketchManager.InsertSketch(true);
            }
            finally
            {
                SetSketchDatabaseMode(doc, false);
                try { app.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, prevInputDimVal); } catch { }
            }

            if (string.IsNullOrEmpty(actualSketchName))
            {
                IFeature lastSk = FindLastSketchFeature(doc, null);
                if (lastSk != null) actualSketchName = lastSk.Name;
            }

            var result = new Dictionary<string, object>();
            result["success"] = (lineCount + arcCount + circleCount + ellipseCount) > 0;
            result["status"] = (lineCount + arcCount + circleCount + ellipseCount) > 0 ? "Basarili" : "Sorunlu";
            result["sketch_name"] = actualSketchName;
            result["plane_used"] = resolvedPlaneName;
            result["line_segment_count"] = lineCount;
            result["arc_segment_count"] = arcCount;
            result["circle_count"] = circleCount;
            result["ellipse_count"] = ellipseCount;
            result["constraint_status"] = constraintStatusName;
            return result;
        }

        private static void PopulatePlanePoseInfo(ISldWorks app, IFeature planeFeat, Dictionary<string, object> result, double[] expectedNormal = null)
        {
            if (app == null || planeFeat == null || result == null) return;
            try
            {
                IRefPlane rp = planeFeat.GetSpecificFeature2() as IRefPlane;
                IMathTransform xf = rp != null ? rp.Transform : null;
                IMathUtility mathUtil = app.GetMathUtility() as IMathUtility;
                if (xf != null && mathUtil != null)
                {
                    double[] origM = TransformPoint(mathUtil, xf, new double[] { 0.0, 0.0, 0.0 });
                    double[] norm = TransformUnitVector(mathUtil, xf, new double[] { 0.0, 0.0, 1.0 });
                    result["plane_origin_mm"] = new double[] { MetersToMm(origM[0]), MetersToMm(origM[1]), MetersToMm(origM[2]) };
                    result["plane_normal"] = new double[] { Math.Round(norm[0], 6), Math.Round(norm[1], 6), Math.Round(norm[2], 6) };
                    if (expectedNormal != null && expectedNormal.Length >= 3)
                    {
                        double[] reqN = new double[] { expectedNormal[0], expectedNormal[1], expectedNormal[2] };
                        Normalize3D(reqN);
                        double dot = norm[0] * reqN[0] + norm[1] * reqN[1] + norm[2] * reqN[2];
                        result["normal_dot_requested"] = Math.Round(dot, 6);
                        result["extrude_reverse_for_positive_normal"] = dot < 0.0;
                    }
                }
            }
            catch { }
        }

        // 7b2b. Create a 3D line sketch between two world points (mm)
        public Dictionary<string, object> Create3DLineSketch(
            double[] startMm,
            double[] endMm,
            bool construction,
            string sketchName)
        {
            if (startMm == null || startMm.Length < 3 || endMm == null || endMm.Length < 3)
            {
                throw new ArgumentException("start_mm ve end_mm [x, y, z] olarak 3 deger icermelidir.");
            }

            ISldWorks app = GetConnectedApp(false, true);
            IModelDoc2 doc = (IModelDoc2)app.ActiveDoc;
            if (doc == null || doc.GetType() != (int)swDocumentTypes_e.swDocPART)
            {
                throw new InvalidOperationException("Aktif bir Parca (Part) belgesi yok.");
            }

            if (doc.SketchManager.ActiveSketch != null)
            {
                doc.SketchManager.InsertSketch(true);
            }

            bool prevInputDimVal = false;
            try
            {
                prevInputDimVal = app.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate);
                app.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, false);
            }
            catch { }

            string actualName = "";
            bool lineOk = false;
            try
            {
                doc.ClearSelection2(true);
                doc.SketchManager.Insert3DSketch(true);
                ISketch activeSk = doc.SketchManager.ActiveSketch as ISketch;
                SetSketchDatabaseMode(doc, true);

                ISketchSegment seg = doc.SketchManager.CreateLine(
                    MmToMeters(startMm[0]), MmToMeters(startMm[1]), MmToMeters(startMm[2]),
                    MmToMeters(endMm[0]), MmToMeters(endMm[1]), MmToMeters(endMm[2])) as ISketchSegment;
                if (seg != null)
                {
                    lineOk = true;
                    if (construction)
                    {
                        try { seg.ConstructionGeometry = true; } catch { }
                    }
                }

                SetSketchDatabaseMode(doc, false);
                if (activeSk != null)
                {
                    IFeature skFeat = activeSk as IFeature;
                    if (skFeat != null)
                    {
                        if (!string.IsNullOrWhiteSpace(sketchName))
                        {
                            try { skFeat.Name = sketchName.Trim(); } catch { }
                        }
                        actualName = skFeat.Name;
                    }
                }

                doc.ClearSelection2(true);
                doc.SketchManager.Insert3DSketch(true);
            }
            finally
            {
                SetSketchDatabaseMode(doc, false);
                try { app.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, prevInputDimVal); } catch { }
            }

            if (string.IsNullOrEmpty(actualName))
            {
                IFeature lastSk = FindLastSketchFeature(doc, null);
                if (lastSk != null) actualName = lastSk.Name;
            }

            double dx = endMm[0] - startMm[0];
            double dy = endMm[1] - startMm[1];
            double dz = endMm[2] - startMm[2];
            double lenMm = Math.Sqrt(dx * dx + dy * dy + dz * dz);

            return new Dictionary<string, object>
            {
                { "success", lineOk },
                { "status", lineOk ? "Basarili" : "Sorunlu" },
                { "sketch_name", actualName },
                { "length_mm", Math.Round(lenMm, 4) },
                { "construction", construction },
                { "start_mm", new double[] { startMm[0], startMm[1], startMm[2] } },
                { "end_mm", new double[] { endMm[0], endMm[1], endMm[2] } }
            };
        }

        // 7b2c. Create a Reference Plane passing through origin_mm with normal toward normal_target_mm or normal_dir
        public Dictionary<string, object> CreatePlaneFromPoints(
            double[] originMm,
            double[] normalTargetMm,
            double[] normalDir,
            string planeName)
        {
            if (originMm == null || originMm.Length < 3)
            {
                throw new ArgumentException("origin_mm [x, y, z] belirtilmelidir.");
            }

            double[] n;
            if (normalTargetMm != null && normalTargetMm.Length >= 3)
            {
                n = new double[]
                {
                    normalTargetMm[0] - originMm[0],
                    normalTargetMm[1] - originMm[1],
                    normalTargetMm[2] - originMm[2]
                };
            }
            else if (normalDir != null && normalDir.Length >= 3)
            {
                n = new double[] { normalDir[0], normalDir[1], normalDir[2] };
            }
            else
            {
                throw new ArgumentException("normal_target_mm veya normal_dir belirtilmelidir.");
            }

            double nLen = Math.Sqrt(n[0] * n[0] + n[1] * n[1] + n[2] * n[2]);
            if (nLen < 1e-9)
            {
                throw new ArgumentException("Duzlem normal vektoru sifir olamaz.");
            }
            Normalize3D(n);

            double[] tmp = Math.Abs(n[0]) < 0.9 ? new double[] { 1.0, 0.0, 0.0 } : new double[] { 0.0, 1.0, 0.0 };
            double[] v = CrossProduct3D(n, tmp);
            Normalize3D(v);
            double[] u = CrossProduct3D(v, n);
            Normalize3D(u);

            ISldWorks app = GetConnectedApp(false, true);
            IModelDoc2 doc = (IModelDoc2)app.ActiveDoc;
            if (doc == null || doc.GetType() != (int)swDocumentTypes_e.swDocPART)
            {
                throw new InvalidOperationException("Aktif bir Parca (Part) belgesi yok.");
            }

            if (doc.SketchManager.ActiveSketch != null)
            {
                doc.SketchManager.InsertSketch(true);
            }

            double[] oM = new double[] { MmToMeters(originMm[0]), MmToMeters(originMm[1]), MmToMeters(originMm[2]) };
            double spanM = 0.05;
            double[] p1M = new double[] { oM[0] + spanM * u[0], oM[1] + spanM * u[1], oM[2] + spanM * u[2] };
            double[] p2M = new double[] { oM[0] + spanM * v[0], oM[1] + spanM * v[1], oM[2] + spanM * v[2] };

            IFeature helperSkFeat = null;
            ISketchPoint sp0 = null, sp1 = null, sp2 = null;
            bool prevInputDimVal = false;
            try
            {
                prevInputDimVal = app.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate);
                app.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, false);
            }
            catch { }

            try
            {
                doc.ClearSelection2(true);
                doc.SketchManager.Insert3DSketch(true);
                ISketch activeSk = doc.SketchManager.ActiveSketch as ISketch;
                SetSketchDatabaseMode(doc, true);
                sp0 = doc.SketchManager.CreatePoint(oM[0], oM[1], oM[2]) as ISketchPoint;
                sp1 = doc.SketchManager.CreatePoint(p1M[0], p1M[1], p1M[2]) as ISketchPoint;
                sp2 = doc.SketchManager.CreatePoint(p2M[0], p2M[1], p2M[2]) as ISketchPoint;
                SetSketchDatabaseMode(doc, false);
                if (activeSk != null)
                {
                    helperSkFeat = activeSk as IFeature;
                    if (helperSkFeat != null && !string.IsNullOrWhiteSpace(planeName))
                    {
                        try { helperSkFeat.Name = planeName.Trim() + "_RefPts"; } catch { }
                    }
                }
                doc.ClearSelection2(true);
                doc.SketchManager.Insert3DSketch(true);
            }
            finally
            {
                SetSketchDatabaseMode(doc, false);
                try { app.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, prevInputDimVal); } catch { }
            }

            if (helperSkFeat == null)
            {
                helperSkFeat = FindLastSketchFeature(doc, null);
            }

            IFeature createdPlane = null;
            IFeatureManager featMgr;
            IModelView modView;
            FreezeViewportAndTree(doc, out featMgr, out modView);
            try
            {
                ISelectionMgr selMgr = (ISelectionMgr)doc.SelectionManager;
                SelectData sd0 = selMgr.CreateSelectData(); if (sd0 != null) sd0.Mark = 0;
                SelectData sd1 = selMgr.CreateSelectData(); if (sd1 != null) sd1.Mark = 1;
                SelectData sd2 = selMgr.CreateSelectData(); if (sd2 != null) sd2.Mark = 2;

                doc.ClearSelection2(true);
                bool selOk = (sp0 != null && sp1 != null && sp2 != null)
                    && sp0.Select4(false, sd0)
                    && sp1.Select4(true, sd1)
                    && sp2.Select4(true, sd2);

                if (!selOk && helperSkFeat != null)
                {
                    ISketch skObj = helperSkFeat.GetSpecificFeature2() as ISketch;
                    object[] pts = skObj != null ? skObj.GetSketchPoints2() as object[] : null;
                    if (pts != null && pts.Length >= 3)
                    {
                        doc.ClearSelection2(true);
                        SelectData[] marks = new SelectData[] { sd0, sd1, sd2 };
                        int picked = 0;
                        for (int i = pts.Length - 1; i >= 0 && picked < 3; i--)
                        {
                            ISketchPoint pt = pts[i] as ISketchPoint;
                            if (pt != null && pt.Select4(picked > 0, marks[picked]))
                            {
                                picked++;
                            }
                        }
                        selOk = picked == 3;
                    }
                }

                if (!selOk)
                {
                    throw new InvalidOperationException("3B referans noktalari duzlem olusturmak icin secilemedi.");
                }

                int cCoin = (int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_Coincident;
                createdPlane = doc.FeatureManager.InsertRefPlane(cCoin, 0.0, cCoin, 0.0, cCoin, 0.0) as IFeature;
                if (createdPlane == null)
                {
                    // Fallback with Mark=0 for all three points
                    doc.ClearSelection2(true);
                    if (sp0 != null && sp1 != null && sp2 != null
                        && sp0.Select4(false, sd0) && sp1.Select4(true, sd0) && sp2.Select4(true, sd0))
                    {
                        object rpObj = doc.CreatePlaneThru3Points3(true);
                        createdPlane = rpObj as IFeature;
                    }
                }
                if (createdPlane == null)
                {
                    throw new InvalidOperationException("3 noktadan referans duzlemi (InsertRefPlane) olusturulamadi.");
                }

                if (!string.IsNullOrWhiteSpace(planeName))
                {
                    try { createdPlane.Name = planeName.Trim(); } catch { }
                }

                if (helperSkFeat != null)
                {
                    try
                    {
                        doc.ClearSelection2(true);
                        helperSkFeat.Select2(false, 0);
                        doc.BlankSketch();
                    }
                    catch { }
                }

                doc.ClearSelection2(true);
            }
            finally
            {
                RestoreViewportAndTree(featMgr, modView);
            }

            bool isWarning = false;
            int errCode = 0;
            try { errCode = createdPlane.GetErrorCode2(out isWarning); } catch { }

            var result = new Dictionary<string, object>();
            result["success"] = errCode == 0;
            result["status"] = errCode == 0 ? "Basarili" : "Sorunlu";
            result["plane_name"] = createdPlane.Name;
            result["feature_name"] = createdPlane.Name;
            result["helper_sketch"] = helperSkFeat != null ? helperSkFeat.Name : "";
            result["requested_origin_mm"] = new double[] { originMm[0], originMm[1], originMm[2] };
            result["requested_normal"] = new double[] { Math.Round(n[0], 6), Math.Round(n[1], 6), Math.Round(n[2], 6) };
            PopulatePlanePoseInfo(app, createdPlane, result, n);
            result["rebuild_healthy"] = errCode == 0;
            result["error_code"] = errCode;
            result["is_warning"] = isWarning;
            return result;
        }

        // 7b2d. Mirror features or solid bodies across a Reference Plane (InsertMirrorFeature2)
        public Dictionary<string, object> MirrorFeatures(
            string mirrorPlane,
            List<string> featureNames,
            List<string> bodyNames,
            bool geometryPattern,
            bool merge,
            string featureName)
        {
            ISldWorks app = GetConnectedApp(false, true);
            IModelDoc2 doc = (IModelDoc2)app.ActiveDoc;
            if (doc == null || doc.GetType() != (int)swDocumentTypes_e.swDocPART)
            {
                throw new InvalidOperationException("Aktif bir Parca (Part) belgesi yok.");
            }
            if (doc.SketchManager.ActiveSketch != null)
            {
                doc.SketchManager.InsertSketch(true);
            }

            string planeReq = string.IsNullOrWhiteSpace(mirrorPlane) ? "Right" : mirrorPlane.Trim();
            string resolvedPlaneName;
            IFeature planeFeat = FindReferencePlane(doc, planeReq, out resolvedPlaneName, IsCanonicalPlaneAlias(planeReq));
            if (planeFeat == null)
            {
                throw new InvalidOperationException("Aynalama duzlemi bulunamadi: " + planeReq);
            }

            bool mirrorFeaturesMode = featureNames != null && featureNames.Count > 0;
            bool mirrorBodiesMode = !mirrorFeaturesMode && bodyNames != null && bodyNames.Count > 0;
            if (!mirrorFeaturesMode && !mirrorBodiesMode)
            {
                throw new ArgumentException("Aynalanacak feature_names veya body_names belirtilmelidir.");
            }

            var targetFeats = new List<IFeature>();
            var targetBodies = new List<IBody2>();
            if (mirrorFeaturesMode)
            {
                foreach (string fn in featureNames)
                {
                    if (string.IsNullOrWhiteSpace(fn)) continue;
                    IFeature f = FindFeatureByName(doc, fn.Trim());
                    if (f == null) throw new InvalidOperationException("Aynalanacak unsur bulunamadi: " + fn);
                    targetFeats.Add(f);
                }
            }
            else
            {
                IPartDoc part = (IPartDoc)doc;
                object[] rawBodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
                var allBodies = new List<IBody2>();
                if (rawBodies != null)
                {
                    foreach (object bo in rawBodies)
                    {
                        IBody2 b = bo as IBody2;
                        if (b != null) allBodies.Add(b);
                    }
                }
                foreach (string bn in bodyNames)
                {
                    if (string.IsNullOrWhiteSpace(bn)) continue;
                    IBody2 found = null;
                    foreach (IBody2 b in allBodies)
                    {
                        if (string.Equals(b.Name, bn.Trim(), StringComparison.OrdinalIgnoreCase))
                        {
                            found = b;
                            break;
                        }
                    }
                    if (found == null) throw new InvalidOperationException("Aynalanacak govde bulunamadi: " + bn);
                    targetBodies.Add(found);
                }
            }

            IFeature mirrorFeat = null;
            bool usedGeomPattern = geometryPattern;
            IFeatureManager featMgr;
            IModelView modView;
            FreezeViewportAndTree(doc, out featMgr, out modView);
            try
            {
                ISelectionMgr selMgr = (ISelectionMgr)doc.SelectionManager;
                if (mirrorFeaturesMode)
                {
                    bool[] geomTries = geometryPattern ? new bool[] { true } : new bool[] { false, true };
                    foreach (bool tryGeom in geomTries)
                    {
                        doc.ClearSelection2(true);
                        if (!planeFeat.Select2(false, 2))
                        {
                            throw new InvalidOperationException("Aynalama duzlemi secilemedi: " + resolvedPlaneName);
                        }
                        foreach (IFeature tf in targetFeats)
                        {
                            if (!tf.Select2(true, 1))
                            {
                                throw new InvalidOperationException("Aynalanacak unsur secilemedi: " + tf.Name);
                            }
                        }
                        mirrorFeat = doc.FeatureManager.InsertMirrorFeature2(
                            false,
                            tryGeom,
                            false,
                            false,
                            (int)swFeatureScope_e.swFeatureScope_AllBodies);
                        if (mirrorFeat != null)
                        {
                            bool fw = false;
                            int ec = 0;
                            try { ec = mirrorFeat.GetErrorCode2(out fw); } catch { }
                            if (ec == 0)
                            {
                                usedGeomPattern = tryGeom;
                                break;
                            }
                            try { mirrorFeat.Select2(false, 0); doc.Extension.DeleteSelection2(0); } catch { }
                            mirrorFeat = null;
                        }
                    }
                }
                else
                {
                    doc.ClearSelection2(true);
                    if (!planeFeat.Select2(false, 2))
                    {
                        throw new InvalidOperationException("Aynalama duzlemi secilemedi: " + resolvedPlaneName);
                    }
                    SelectData sdBody = selMgr.CreateSelectData();
                    if (sdBody != null) sdBody.Mark = 256;
                    foreach (IBody2 tb in targetBodies)
                    {
                        if (!tb.Select2(true, sdBody))
                        {
                            throw new InvalidOperationException("Aynalanacak govde secilemedi: " + tb.Name);
                        }
                    }
                    mirrorFeat = doc.FeatureManager.InsertMirrorFeature2(
                        true,
                        false,
                        merge,
                        false,
                        (int)swFeatureScope_e.swFeatureScope_AllBodies);
                }

                if (mirrorFeat == null)
                {
                    doc.ClearSelection2(true);
                    throw new InvalidOperationException("Aynalama islemi (InsertMirrorFeature2) basarisiz oldu.");
                }

                if (!string.IsNullOrWhiteSpace(featureName))
                {
                    try { mirrorFeat.Name = featureName.Trim(); } catch { }
                }

                doc.ClearSelection2(true);
            }
            finally
            {
                RestoreViewportAndTree(featMgr, modView);
            }

            doc.ForceRebuild3(false);
            doc.ViewZoomtofit2();

            bool isWarning = false;
            int errCode = 0;
            try { errCode = mirrorFeat.GetErrorCode2(out isWarning); } catch { }
            List<Dictionary<string, object>> rebuildErrors = CollectRebuildErrors(doc);
            bool healthy = (errCode == 0) && (rebuildErrors.Count == 0);

            var result = new Dictionary<string, object>();
            result["success"] = healthy;
            result["status"] = healthy ? "Basarili" : "Sorunlu";
            result["feature_name"] = mirrorFeat.Name;
            result["feature_type"] = mirrorFeat.GetTypeName2();
            result["mirror_plane"] = resolvedPlaneName;
            result["mode"] = mirrorFeaturesMode ? "features" : "bodies";
            result["geometry_pattern_used"] = usedGeomPattern;
            result["rebuild_healthy"] = healthy;
            result["error_code"] = errCode;
            result["is_warning"] = isWarning;
            if (rebuildErrors.Count > 0) result["rebuild_errors"] = rebuildErrors;
            result["geometry_summary"] = GetSolidGeometrySummary(doc);
            return result;
        }

        // 7b2e. Rename an existing feature in the active document
        public Dictionary<string, object> RenameFeature(string currentName, string newName)
        {
            if (string.IsNullOrWhiteSpace(currentName) || string.IsNullOrWhiteSpace(newName))
            {
                throw new ArgumentException("current_name ve new_name belirtilmelidir.");
            }
            ISldWorks app = GetConnectedApp(false, true);
            IModelDoc2 doc = (IModelDoc2)app.ActiveDoc;
            if (doc == null)
            {
                throw new InvalidOperationException("Aktif bir SolidWorks belgesi yok.");
            }
            IFeature feat = FindFeatureByName(doc, currentName.Trim());
            if (feat == null)
            {
                throw new InvalidOperationException("Unsur bulunamadi: " + currentName);
            }
            string oldName = feat.Name;
            feat.Name = newName.Trim();
            return new Dictionary<string, object>
            {
                { "success", string.Equals(feat.Name, newName.Trim(), StringComparison.OrdinalIgnoreCase) },
                { "old_name", oldName },
                { "feature_name", feat.Name },
                { "feature_type", feat.GetTypeName2() }
            };
        }

        // 7b2f. Delete named features cleanly from active document
        public Dictionary<string, object> DeleteFeatures(
            List<string> featureNames,
            bool deleteAbsorbed,
            bool deleteChildren)
        {
            if (featureNames == null || featureNames.Count == 0)
            {
                throw new ArgumentException("Silinecek feature_names listesi bos olamaz.");
            }
            ISldWorks app = GetConnectedApp(false, true);
            IModelDoc2 doc = (IModelDoc2)app.ActiveDoc;
            if (doc == null)
            {
                throw new InvalidOperationException("Aktif bir SolidWorks belgesi yok.");
            }
            if (doc.SketchManager.ActiveSketch != null)
            {
                doc.SketchManager.InsertSketch(true);
            }

            int opts = 0;
            if (deleteAbsorbed) opts |= (int)swDeleteSelectionOptions_e.swDelete_Absorbed;
            if (deleteChildren) opts |= (int)swDeleteSelectionOptions_e.swDelete_Children;

            var deleted = new List<string>();
            var notFound = new List<string>();
            var failed = new List<string>();

            foreach (string rawName in featureNames)
            {
                if (string.IsNullOrWhiteSpace(rawName)) continue;
                string fn = rawName.Trim();
                IFeature feat = FindFeatureByName(doc, fn);
                if (feat == null)
                {
                    notFound.Add(fn);
                    continue;
                }
                doc.ClearSelection2(true);
                if (feat.Select2(false, 0) && doc.Extension.DeleteSelection2(opts))
                {
                    deleted.Add(fn);
                }
                else
                {
                    failed.Add(fn);
                }
                doc.ClearSelection2(true);
            }

            doc.ForceRebuild3(false);
            doc.ViewZoomtofit2();
            List<Dictionary<string, object>> rebuildErrors = CollectRebuildErrors(doc);

            return new Dictionary<string, object>
            {
                { "success", failed.Count == 0 && rebuildErrors.Count == 0 },
                { "deleted", deleted },
                { "not_found", notFound },
                { "failed", failed },
                { "rebuild_healthy", rebuildErrors.Count == 0 },
                { "geometry_summary", GetSolidGeometrySummary(doc) }
            };
        }

        // 7b3. List all solid bodies in active Part document
        public Dictionary<string, object> ListBodies()
        {
            ISldWorks app = GetConnectedApp(false, true);
            IModelDoc2 doc = (IModelDoc2)app.ActiveDoc;
            if (doc == null || doc.GetType() != (int)swDocumentTypes_e.swDocPART)
            {
                throw new InvalidOperationException("Aktif bir Parca (Part) belgesi yok.");
            }

            IPartDoc part = (IPartDoc)doc;
            object[] bodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            var list = new List<Dictionary<string, object>>();

            if (bodies != null)
            {
                foreach (object bObj in bodies)
                {
                    IBody2 body = bObj as IBody2;
                    if (body == null) continue;
                    var info = new Dictionary<string, object>();
                    info["name"] = body.Name;
                    info["face_count"] = body.GetFaceCount();
                    info["edge_count"] = body.GetEdgeCount();
                    try
                    {
                        double[] mp = body.GetMassProperties(0.0) as double[];
                        if (mp != null && mp.Length >= 5)
                        {
                            info["center_mm"] = new double[] { MetersToMm(mp[0]), MetersToMm(mp[1]), MetersToMm(mp[2]) };
                            info["volume_mm3"] = Math.Round(mp[3] * 1e9, 2);
                            info["surface_area_mm2"] = Math.Round(mp[4] * 1e6, 2);
                        }
                    }
                    catch { }
                    try
                    {
                        double[] box = body.GetBodyBox() as double[];
                        if (box != null && box.Length >= 6)
                        {
                            info["min_point_mm"] = new double[] { MetersToMm(box[0]), MetersToMm(box[1]), MetersToMm(box[2]) };
                            info["max_point_mm"] = new double[] { MetersToMm(box[3]), MetersToMm(box[4]), MetersToMm(box[5]) };
                        }
                    }
                    catch { }
                    list.Add(info);
                }
            }

            return new Dictionary<string, object>
            {
                { "success", true },
                { "status", "Basarili" },
                { "solid_body_count", list.Count },
                { "bodies", list }
            };
        }

        // 7b4. Boolean Combine Bodies (Subtract / Add / Intersect) using InsertCombineFeature
        public Dictionary<string, object> CombineBodies(
            string operation,
            string mainBodyName,
            List<string> toolBodyNames,
            string featureName)
        {
            string opNorm = (operation ?? "subtract").Trim().ToLowerInvariant();
            int opType;
            if (opNorm == "subtract" || opNorm == "cut")
                opType = (int)swBodyOperationType_e.SWBODYCUT;
            else if (opNorm == "add" || opNorm == "join" || opNorm == "union")
                opType = (int)swBodyOperationType_e.SWBODYADD;
            else if (opNorm == "intersect" || opNorm == "common")
                opType = (int)swBodyOperationType_e.SWBODYINTERSECT;
            else
                throw new ArgumentException("Gecersiz combine operation: " + operation + " (subtract | add | intersect).");

            ISldWorks app = GetConnectedApp(false, true);
            IModelDoc2 doc = (IModelDoc2)app.ActiveDoc;
            if (doc == null || doc.GetType() != (int)swDocumentTypes_e.swDocPART)
            {
                throw new InvalidOperationException("Aktif bir Parca (Part) belgesi yok.");
            }
            if (doc.SketchManager.ActiveSketch != null)
            {
                doc.SketchManager.InsertSketch(true);
            }

            IPartDoc part = (IPartDoc)doc;
            object[] rawBodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            if (rawBodies == null || rawBodies.Length < 2)
            {
                throw new InvalidOperationException("Combine islemi icin en az 2 kati govde gereklidir.");
            }

            var allBodies = new List<IBody2>();
            foreach (object o in rawBodies)
            {
                IBody2 b = o as IBody2;
                if (b != null) allBodies.Add(b);
            }

            IBody2 mainBody = null;
            if (!string.IsNullOrWhiteSpace(mainBodyName))
            {
                foreach (IBody2 b in allBodies)
                {
                    if (string.Equals(b.Name, mainBodyName.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        mainBody = b;
                        break;
                    }
                }
                if (mainBody == null)
                {
                    throw new InvalidOperationException("main_body bulunamadi: " + mainBodyName);
                }
            }
            else
            {
                // Pick largest volume body as main body
                double bestVol = -1.0;
                foreach (IBody2 b in allBodies)
                {
                    double vol = 0.0;
                    try
                    {
                        double[] mp = b.GetMassProperties(0.0) as double[];
                        if (mp != null && mp.Length >= 4) vol = mp[3];
                    }
                    catch { }
                    if (vol > bestVol)
                    {
                        bestVol = vol;
                        mainBody = b;
                    }
                }
            }

            var toolBodies = new List<IBody2>();
            if (toolBodyNames != null && toolBodyNames.Count > 0)
            {
                foreach (string tName in toolBodyNames)
                {
                    IBody2 found = null;
                    foreach (IBody2 b in allBodies)
                    {
                        if (string.Equals(b.Name, tName.Trim(), StringComparison.OrdinalIgnoreCase))
                        {
                            found = b;
                            break;
                        }
                    }
                    if (found == null) throw new InvalidOperationException("tool_body bulunamadi: " + tName);
                    if (!object.ReferenceEquals(found, mainBody)) toolBodies.Add(found);
                }
            }
            else
            {
                foreach (IBody2 b in allBodies)
                {
                    if (!object.ReferenceEquals(b, mainBody)) toolBodies.Add(b);
                }
            }

            if (toolBodies.Count == 0)
            {
                throw new InvalidOperationException("Combine icin tool_bodies bulunamadi.");
            }

            IFeature combFeat = null;
            IFeatureManager featMgr;
            IModelView modView;
            FreezeViewportAndTree(doc, out featMgr, out modView);
            try
            {
                doc.ClearSelection2(true);
                if (opType == (int)swBodyOperationType_e.SWBODYCUT)
                {
                    object[] toolArr = new object[toolBodies.Count];
                    for (int i = 0; i < toolBodies.Count; i++) toolArr[i] = toolBodies[i];
                    combFeat = doc.FeatureManager.InsertCombineFeature(opType, (Body2)mainBody, toolArr);

                    if (combFeat == null)
                    {
                        // Fallback: Mark=1 main, Mark=2 tools
                        doc.ClearSelection2(true);
                        ISelectionMgr selMgr = (ISelectionMgr)doc.SelectionManager;
                        SelectData sdMain = selMgr.CreateSelectData();
                        if (sdMain != null) sdMain.Mark = 1;
                        mainBody.Select2(false, sdMain);

                        SelectData sdTool = selMgr.CreateSelectData();
                        if (sdTool != null) sdTool.Mark = 2;
                        foreach (IBody2 tb in toolBodies) tb.Select2(true, sdTool);

                        combFeat = doc.FeatureManager.InsertCombineFeature(opType, null, new object[0]);
                    }
                }
                else
                {
                    object[] addArr = new object[toolBodies.Count + 1];
                    addArr[0] = mainBody;
                    for (int i = 0; i < toolBodies.Count; i++) addArr[i + 1] = toolBodies[i];
                    combFeat = doc.FeatureManager.InsertCombineFeature(opType, null, addArr);

                    if (combFeat == null)
                    {
                        doc.ClearSelection2(true);
                        ISelectionMgr selMgr = (ISelectionMgr)doc.SelectionManager;
                        SelectData sd = selMgr.CreateSelectData();
                        if (sd != null) sd.Mark = 2;
                        mainBody.Select2(false, sd);
                        foreach (IBody2 tb in toolBodies) tb.Select2(true, sd);
                        combFeat = doc.FeatureManager.InsertCombineFeature(opType, null, new object[0]);
                    }
                }

                if (combFeat == null)
                {
                    doc.ClearSelection2(true);
                    throw new InvalidOperationException("InsertCombineFeature basarisiz oldu (" + opNorm + "). Govdelerin gercekten kesistiginden emin olun.");
                }

                if (!string.IsNullOrWhiteSpace(featureName))
                {
                    try { combFeat.Name = featureName.Trim(); } catch { }
                }
                doc.ClearSelection2(true);
            }
            finally
            {
                RestoreViewportAndTree(featMgr, modView);
            }

            doc.ViewZoomtofit2();

            bool isWarning = false;
            int errCode = 0;
            try { errCode = combFeat.GetErrorCode2(out isWarning); } catch { }
            List<Dictionary<string, object>> rebuildErrors = CollectRebuildErrors(doc);
            bool healthy = (errCode == 0) && (rebuildErrors.Count == 0);

            return new Dictionary<string, object>
            {
                { "success", healthy },
                { "status", healthy ? "Basarili" : "Sorunlu" },
                { "operation", opNorm },
                { "feature_name", combFeat.Name },
                { "tool_count", toolBodies.Count },
                { "rebuild_healthy", healthy },
                { "error_code", errCode },
                { "geometry_summary", GetSolidGeometrySummary(doc) }
            };
        }

        // 7b5. Filtered & Per-Edge Safe Fillet for CFD smoothing
        public Dictionary<string, object> FilletEdgesSafe(
            double radiusMm,
            List<double[]> edgeCoordinatesMm,
            bool selectAllSharpEdges,
            double[] minXyzMm,
            double[] maxXyzMm,
            double minAngleDeg,
            double maxAngleDeg,
            double minEdgeLengthMm,
            List<double> fallbackRadiiMm,
            bool perEdgeFallback,
            double maxSeconds = 45.0)
        {
            if (radiusMm <= 0.0) throw new ArgumentException("radius_mm > 0 olmalidir.");
            Stopwatch sw = Stopwatch.StartNew();
            double budgetSeconds = (maxSeconds > 0.0 && !double.IsNaN(maxSeconds) && !double.IsInfinity(maxSeconds))
                ? Math.Min(maxSeconds, 120.0)
                : 45.0;

            ISldWorks app;
            IModelDoc2 doc = GetActiveDocChecked(out app, (int)swDocumentTypes_e.swDocPART);
            if (doc.SketchManager.ActiveSketch != null) doc.SketchManager.InsertSketch(true);

            Logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "FilletEdgesSafe called: radiusMm={0}, coordCount={1}, selectAllSharp={2}, budget={3:0.#}s",
                radiusMm, edgeCoordinatesMm != null ? edgeCoordinatesMm.Count : 0, selectAllSharpEdges, budgetSeconds));
            CadHudOverlay.UpdateStatus(
                "ÇİZİYOR",
                "Güvenli kenar radyüsü uygulanıyor...",
                string.Format(CultureInfo.InvariantCulture, "R={0:0.##} mm (bütçe {1:0}s)", radiusMm, budgetSeconds),
                70);

            bool needSharpCheck = (edgeCoordinatesMm == null || edgeCoordinatesMm.Count == 0);
            List<EdgeCandidate> candidates = CollectBodyEdgeCandidates(doc, needSharpCheck);
            var matched = new List<EdgeCandidate>();

            if (edgeCoordinatesMm != null && edgeCoordinatesMm.Count > 0)
            {
                foreach (double[] coord in edgeCoordinatesMm)
                {
                    ThrowIfCancelled();
                    if (coord == null || coord.Length < 3) continue;
                    double tx = MmToMeters(coord[0]), ty = MmToMeters(coord[1]), tz = MmToMeters(coord[2]);
                    EdgeCandidate best = null;
                    double bestD = double.MaxValue;
                    foreach (EdgeCandidate c in candidates)
                    {
                        if (c.MidpointM == null) continue;
                        double d = Math.Sqrt(Math.Pow(c.MidpointM[0] - tx, 2) + Math.Pow(c.MidpointM[1] - ty, 2) + Math.Pow(c.MidpointM[2] - tz, 2));
                        if (d < bestD) { bestD = d; best = c; }
                    }
                    if (best != null && !best.Selected)
                    {
                        best.Selected = true;
                        matched.Add(best);
                    }
                }
            }
            else if (selectAllSharpEdges || minXyzMm != null || maxXyzMm != null)
            {
                foreach (EdgeCandidate c in candidates)
                {
                    ThrowIfCancelled();
                    if (!c.IsSharp || c.MidpointM == null) continue;
                    double mx = MetersToMm(c.MidpointM[0]), my = MetersToMm(c.MidpointM[1]), mz = MetersToMm(c.MidpointM[2]);
                    if (minXyzMm != null && minXyzMm.Length >= 3)
                    {
                        if (mx < minXyzMm[0] || my < minXyzMm[1] || mz < minXyzMm[2]) continue;
                    }
                    if (maxXyzMm != null && maxXyzMm.Length >= 3)
                    {
                        if (mx > maxXyzMm[0] || my > maxXyzMm[1] || mz > maxXyzMm[2]) continue;
                    }
                    if (minEdgeLengthMm > 0.0)
                    {
                        double lenMm = ComputeEdgeLengthMm(c.Edge);
                        if (lenMm < minEdgeLengthMm) continue;
                    }
                    if (minAngleDeg > 0.0 || maxAngleDeg < 180.0)
                    {
                        double ang = ComputeEdgeInteriorAngleDeg(c.Edge, c.MidpointM);
                        if (ang >= 0.0 && (ang < minAngleDeg || ang > maxAngleDeg)) continue;
                    }
                    matched.Add(c);
                }
            }

            if (matched.Count == 0)
            {
                return new Dictionary<string, object>
                {
                    { "success", false }, { "status", "KenarBulunamadi" },
                    { "matched_count", 0 }, { "succeeded_count", 0 }, { "failed_count", 0 },
                    { "elapsed_ms", sw.ElapsedMilliseconds }
                };
            }

            var createdFeatures = new List<string>();
            var failedMidpoints = new List<double[]>();
            int succeededEdges = 0;
            bool timedOut = false;

            ISelectionMgr selMgr = (ISelectionMgr)doc.SelectionManager;
            SelectData selData = selMgr.CreateSelectData();
            if (selData != null) selData.Mark = 1;

            Func<List<EdgeCandidate>, double, IFeature> tryFillet = (List<EdgeCandidate> edgesToDo, double rMm) =>
            {
                IFeature f = null;
                IFeatureManager fm;
                IModelView mv;
                FreezeViewportAndTree(doc, out fm, out mv);
                try
                {
                    double rM = MmToMeters(rMm);
                    int[] opts = new int[]
                    {
                        (int)swFeatureFilletOptions_e.swFeatureFilletUniformRadius | (int)swFeatureFilletOptions_e.swFeatureFilletPropagate,
                        (int)swFeatureFilletOptions_e.swFeatureFilletUniformRadius,
                        0
                    };
                    foreach (int opt in opts)
                    {
                        ThrowIfCancelled();
                        ReselectEdgeCandidates(doc, edgesToDo, selData);
                        object fo = doc.FeatureManager.FeatureFillet3(
                            opt, rM, 0.0, 0.0,
                            (int)swFeatureFilletType_e.swFeatureFilletType_Simple,
                            (int)swFilletOverFlowType_e.swFilletOverFlowType_Default,
                            (int)swFeatureFilletProfileType_e.swFeatureFilletCircular,
                            null, null, null, null, null, null, null);
                        f = fo as IFeature;
                        if (f != null)
                        {
                            bool iw = false;
                            int ec = 0;
                            try { ec = f.GetErrorCode2(out iw); } catch { }
                            if (ec == 0) break;
                            try { f.Select2(false, 0); doc.Extension.DeleteSelection2(0); } catch { }
                            f = null;
                        }
                    }
                    doc.ClearSelection2(true);
                }
                finally
                {
                    RestoreViewportAndTree(fm, mv);
                }
                return f;
            };

            IFeature batchFeat = tryFillet(matched, radiusMm);
            if (batchFeat != null)
            {
                createdFeatures.Add(batchFeat.Name);
                succeededEdges = matched.Count;
            }
            else if (perEdgeFallback)
            {
                var radiiToTry = new List<double> { radiusMm };
                if (fallbackRadiiMm != null)
                {
                    foreach (double fr in fallbackRadiiMm) if (fr > 0.0) radiiToTry.Add(fr);
                }
                var targetMidsMm = new List<double[]>();
                foreach (EdgeCandidate c in matched)
                {
                    targetMidsMm.Add(new double[] { MetersToMm(c.MidpointM[0]), MetersToMm(c.MidpointM[1]), MetersToMm(c.MidpointM[2]) });
                }

                // Reuse candidate midpoints without calling expensive IsSharpSolidEdge; refresh only after a topology-changing fillet succeeds.
                List<EdgeCandidate> cachedPool = CollectBodyEdgeCandidates(doc, false);
                bool topologyDirty = false;

                for (int ti = 0; ti < targetMidsMm.Count; ti++)
                {
                    ThrowIfCancelled();
                    double[] tm = targetMidsMm[ti];
                    if (sw.Elapsed.TotalSeconds >= budgetSeconds)
                    {
                        timedOut = true;
                        for (int rem = ti; rem < targetMidsMm.Count; rem++)
                        {
                            failedMidpoints.Add(targetMidsMm[rem]);
                        }
                        Logger.Warn("FilletEdgesSafe exceeded time budget (" + budgetSeconds + "s). Stopping fallback early.");
                        break;
                    }

                    if (topologyDirty)
                    {
                        cachedPool = CollectBodyEdgeCandidates(doc, false);
                        topologyDirty = false;
                    }

                    EdgeCandidate best = null;
                    double bestD = double.MaxValue;
                    double tx = MmToMeters(tm[0]), ty = MmToMeters(tm[1]), tz = MmToMeters(tm[2]);
                    foreach (EdgeCandidate fc in cachedPool)
                    {
                        if (fc.MidpointM == null) continue;
                        double d = Math.Sqrt(Math.Pow(fc.MidpointM[0] - tx, 2) + Math.Pow(fc.MidpointM[1] - ty, 2) + Math.Pow(fc.MidpointM[2] - tz, 2));
                        if (d < bestD) { bestD = d; best = fc; }
                    }
                    if (best == null || MetersToMm(bestD) > 2.0) continue;

                    bool ok = false;
                    foreach (double rTry in radiiToTry)
                    {
                        ThrowIfCancelled();
                        if (sw.Elapsed.TotalSeconds >= budgetSeconds)
                        {
                            timedOut = true;
                            break;
                        }
                        IFeature ef = tryFillet(new List<EdgeCandidate> { best }, rTry);
                        if (ef != null)
                        {
                            createdFeatures.Add(ef.Name + "(R" + rTry.ToString("0.#", CultureInfo.InvariantCulture) + ")");
                            succeededEdges++;
                            topologyDirty = true;
                            ok = true;
                            break;
                        }
                    }
                    if (!ok) failedMidpoints.Add(tm);
                    if (timedOut)
                    {
                        for (int rem = ti + 1; rem < targetMidsMm.Count; rem++)
                        {
                            failedMidpoints.Add(targetMidsMm[rem]);
                        }
                        break;
                    }
                }
            }

            doc.ViewZoomtofit2();
            Logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "FilletEdgesSafe finished in {0} ms: matched={1}, succeeded={2}, failed={3}, timedOut={4}",
                sw.ElapsedMilliseconds, matched.Count, succeededEdges, failedMidpoints.Count, timedOut));
            return new Dictionary<string, object>
            {
                { "success", createdFeatures.Count > 0 },
                { "status", timedOut ? "ZamanButcesiAsildi" : (createdFeatures.Count > 0 ? "Basarili" : "Sorunlu") },
                { "timed_out", timedOut },
                { "budget_seconds", budgetSeconds },
                { "elapsed_ms", sw.ElapsedMilliseconds },
                { "matched_count", matched.Count },
                { "succeeded_count", succeededEdges },
                { "failed_count", failedMidpoints.Count },
                { "created_features", createdFeatures },
                { "failed_midpoints_mm", failedMidpoints },
                { "geometry_summary", GetSolidGeometrySummary(doc) }
            };
        }

        private sealed class FaceNormCache
        {
            public bool IsPlane;
            public double[] PlaneNormal;
            public ISurface Surface;
        }

        private static long GetComObjectKey(object comObj)
        {
            if (comObj == null) return 0;
            IntPtr ptr = IntPtr.Zero;
            try
            {
                ptr = Marshal.GetIUnknownForObject(comObj);
                return ptr.ToInt64();
            }
            catch
            {
                return 0;
            }
            finally
            {
                if (ptr != IntPtr.Zero)
                {
                    try { Marshal.Release(ptr); } catch { }
                }
            }
        }

        private static void ComputeEdgeLengthAndMidpointMm(IEdge edge, out double lenMm, out double[] midM)
        {
            lenMm = 0.0;
            midM = null;
            if (edge == null) return;

            try
            {
                ICurve curve = edge.GetCurve() as ICurve;
                ICurveParamData cpd = edge.GetCurveParams3() as ICurveParamData;
                if (curve != null && cpd != null)
                {
                    double uMin = cpd.UMinValue;
                    double uMax = cpd.UMaxValue;
                    double lenM = curve.GetLength3(uMin, uMax);
                    if (lenM > 0.0) lenMm = MetersToMm(lenM);
                    double[] eval = curve.Evaluate2(0.5 * (uMin + uMax), 0) as double[];
                    if (eval != null && eval.Length >= 3)
                    {
                        midM = new double[] { eval[0], eval[1], eval[2] };
                    }
                }
            }
            catch { }

            if (lenMm <= 0.0 || midM == null)
            {
                try
                {
                    IVertex sv = edge.GetStartVertex() as IVertex;
                    IVertex ev = edge.GetEndVertex() as IVertex;
                    if (sv != null && ev != null)
                    {
                        double[] p1 = sv.GetPoint() as double[];
                        double[] p2 = ev.GetPoint() as double[];
                        if (p1 != null && p2 != null && p1.Length >= 3 && p2.Length >= 3)
                        {
                            if (lenMm <= 0.0)
                            {
                                lenMm = MetersToMm(Math.Sqrt(
                                    Math.Pow(p2[0] - p1[0], 2) +
                                    Math.Pow(p2[1] - p1[1], 2) +
                                    Math.Pow(p2[2] - p1[2], 2)));
                            }
                            if (midM == null)
                            {
                                midM = new double[]
                                {
                                    0.5 * (p1[0] + p2[0]),
                                    0.5 * (p1[1] + p2[1]),
                                    0.5 * (p1[2] + p2[2])
                                };
                            }
                        }
                    }
                }
                catch { }
            }

            if (midM == null)
            {
                try
                {
                    double[] cp2 = edge.GetCurveParams2() as double[];
                    if (cp2 != null && cp2.Length >= 6)
                    {
                        midM = new double[]
                        {
                            0.5 * (cp2[0] + cp2[3]),
                            0.5 * (cp2[1] + cp2[4]),
                            0.5 * (cp2[2] + cp2[5])
                        };
                    }
                }
                catch { }
            }
        }

        private static double[] GetCachedFaceNormalAtPoint(IFace2 face, double[] ptM, Dictionary<long, FaceNormCache> cache)
        {
            if (face == null) return null;
            long key = GetComObjectKey(face);
            FaceNormCache entry = null;
            if (key != 0 && cache != null && cache.TryGetValue(key, out entry))
            {
                if (entry.IsPlane && entry.PlaneNormal != null) return entry.PlaneNormal;
                if (entry.Surface != null && ptM != null && ptM.Length >= 3)
                {
                    try
                    {
                        double[] eval = entry.Surface.EvaluateAtPoint(ptM[0], ptM[1], ptM[2]) as double[];
                        if (eval != null && eval.Length >= 3)
                        {
                            double sign = face.FaceInSurfaceSense() ? -1.0 : 1.0;
                            double[] n = new double[] { sign * eval[0], sign * eval[1], sign * eval[2] };
                            Normalize3D(n);
                            return n;
                        }
                    }
                    catch { }
                }
                return EvaluateFaceNormalAtPoint(face, ptM);
            }

            entry = new FaceNormCache();
            try
            {
                ISurface surf = face.GetSurface() as ISurface;
                entry.Surface = surf;
                if (surf != null && surf.IsPlane())
                {
                    entry.IsPlane = true;
                    double[] fn = face.Normal as double[];
                    if (fn != null && fn.Length >= 3)
                    {
                        double[] n = new double[] { fn[0], fn[1], fn[2] };
                        Normalize3D(n);
                        entry.PlaneNormal = n;
                    }
                }
            }
            catch { }

            if (key != 0 && cache != null)
            {
                cache[key] = entry;
            }

            if (entry.IsPlane && entry.PlaneNormal != null) return entry.PlaneNormal;
            if (entry.Surface != null && ptM != null && ptM.Length >= 3)
            {
                try
                {
                    double[] eval = entry.Surface.EvaluateAtPoint(ptM[0], ptM[1], ptM[2]) as double[];
                    if (eval != null && eval.Length >= 3)
                    {
                        double sign = face.FaceInSurfaceSense() ? -1.0 : 1.0;
                        double[] n = new double[] { sign * eval[0], sign * eval[1], sign * eval[2] };
                        Normalize3D(n);
                        return n;
                    }
                }
                catch { }
            }
            return EvaluateFaceNormalAtPoint(face, ptM);
        }

        private static double ComputeEdgeInteriorAngleDegFast(
            IEdge edge,
            double[] midM,
            Dictionary<long, FaceNormCache> cache,
            out int adjacentFaceCount)
        {
            adjacentFaceCount = 0;
            if (edge == null) return -1.0;
            try
            {
                object[] adjFaces = edge.GetTwoAdjacentFaces2() as object[];
                if (adjFaces == null) return -1.0;
                IFace2 f1 = adjFaces.Length > 0 ? adjFaces[0] as IFace2 : null;
                IFace2 f2 = adjFaces.Length > 1 ? adjFaces[1] as IFace2 : null;
                if (f1 != null) adjacentFaceCount++;
                if (f2 != null) adjacentFaceCount++;
                if (f1 == null || f2 == null || midM == null || object.ReferenceEquals(f1, f2)) return -1.0;
                double[] n1 = GetCachedFaceNormalAtPoint(f1, midM, cache);
                double[] n2 = GetCachedFaceNormalAtPoint(f2, midM, cache);
                if (n1 == null || n2 == null) return -1.0;
                double dot = n1[0] * n2[0] + n1[1] * n2[1] + n1[2] * n2[2];
                if (dot > 1.0) dot = 1.0;
                if (dot < -1.0) dot = -1.0;
                double normalAngleDeg = Math.Acos(dot) * 180.0 / Math.PI;
                return 180.0 - normalAngleDeg;
            }
            catch
            {
                return -1.0;
            }
        }

        private static void ComputeFastFaceCenterAndNormal(
            IFace2 face,
            ISurface surf,
            string surfaceType,
            double[] bboxMinMm,
            double[] bboxMaxMm,
            out double[] centerMm,
            out double[] outNormal)
        {
            double cxM = MmToMeters(0.5 * (bboxMinMm[0] + bboxMaxMm[0]));
            double cyM = MmToMeters(0.5 * (bboxMinMm[1] + bboxMaxMm[1]));
            double czM = MmToMeters(0.5 * (bboxMinMm[2] + bboxMaxMm[2]));
            double[] centerM = new double[] { cxM, cyM, czM };

            if (surfaceType != "Plane" && surf != null)
            {
                try
                {
                    double[] uv = face.GetUVBounds() as double[];
                    if (uv != null && uv.Length >= 4)
                    {
                        double uMid = 0.5 * (uv[0] + uv[1]);
                        double vMid = 0.5 * (uv[2] + uv[3]);
                        double[] ev = surf.Evaluate(uMid, vMid, 0, 0) as double[];
                        if (ev != null && ev.Length >= 3)
                        {
                            centerM = new double[] { ev[0], ev[1], ev[2] };
                        }
                    }
                }
                catch { }
            }

            try
            {
                double[] cp = face.GetClosestPointOn(centerM[0], centerM[1], centerM[2]) as double[];
                if (cp != null && cp.Length >= 3)
                {
                    centerM = new double[] { cp[0], cp[1], cp[2] };
                }
            }
            catch { }

            outNormal = null;
            if (surfaceType == "Plane")
            {
                try
                {
                    double[] fn = face.Normal as double[];
                    if (fn != null && fn.Length >= 3)
                    {
                        outNormal = new double[] { fn[0], fn[1], fn[2] };
                        Normalize3D(outNormal);
                    }
                }
                catch { }
            }
            if (outNormal == null)
            {
                outNormal = EvaluateFaceNormalAtPoint(face, centerM) ?? new double[] { 0.0, 0.0, 0.0 };
            }

            centerMm = new double[] { MetersToMm(centerM[0]), MetersToMm(centerM[1]), MetersToMm(centerM[2]) };
            outNormal = new double[] { Math.Round(outNormal[0], 4), Math.Round(outNormal[1], 4), Math.Round(outNormal[2], 4) };
        }

        // 7b6. B-Rep CFD Mesh-Readiness Auditor (edges, faces, dihedral angles, Check3, open surfaces)
        public Dictionary<string, object> InspectCfdGeometry(
            double minEdgeThresholdMm = 5.0,
            double minFaceAreaThresholdMm2 = 25.0,
            double acuteAngleThresholdDeg = 45.0,
            bool forceRebuild = false,
            bool includeCheck3 = true,
            bool includeDihedralAngles = true,
            int maxItems = 200,
            bool includePlanarAndSplitFaces = false)
        {
            Stopwatch totalSw = Stopwatch.StartNew();
            ISldWorks app = GetConnectedApp(false, true);
            IModelDoc2 doc = (IModelDoc2)app.ActiveDoc;
            if (doc == null || doc.GetType() != (int)swDocumentTypes_e.swDocPART)
                throw new InvalidOperationException("Aktif bir Parca (Part) belgesi yok.");

            if (forceRebuild)
            {
                doc.ForceRebuild3(true);
            }

            IPartDoc part = (IPartDoc)doc;
            object[] solidBodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            object[] sheetBodies = part.GetBodies2((int)swBodyType_e.swSheetBody, true) as object[];
            int solidBodyCount = solidBodies != null ? solidBodies.Length : 0;
            int surfaceBodyCount = sheetBodies != null ? sheetBodies.Length : 0;

            var allBodies = new List<IBody2>();
            if (solidBodies != null)
            {
                foreach (object bObj in solidBodies)
                {
                    IBody2 b = bObj as IBody2;
                    if (b != null) allBodies.Add(b);
                }
            }
            if (sheetBodies != null)
            {
                foreach (object bObj in sheetBodies)
                {
                    IBody2 b = bObj as IBody2;
                    if (b != null) allBodies.Add(b);
                }
            }

            int totalFaults = 0;
            int invalidFaceCount = 0;
            int invalidEdgeCount = 0;
            int otherFaultCount = 0;
            int openBoundaryEdgeCount = 0;
            var faultDetails = new List<Dictionary<string, object>>();

            double globalMinEdgeMm = double.MaxValue;
            double globalMinFaceAreaMm2 = double.MaxValue;
            double globalMinDihedralDeg = 180.0;
            int edgesBelow1 = 0, edgesBelow2 = 0, edgesBelowThresh = 0;
            int facesBelow50 = 0, facesBelowThresh = 0, acuteEdges = 0, sharpEdges = 0;
            int totalFaceCount = 0, totalEdgeCount = 0;

            double totalVolumeM3 = 0.0;
            double totalSurfaceAreaM2 = 0.0;
            double gMinX = double.MaxValue, gMinY = double.MaxValue, gMinZ = double.MaxValue;
            double gMaxX = double.MinValue, gMaxY = double.MinValue, gMaxZ = double.MinValue;
            bool hasBounds = false;
            var bodySummaries = new List<Dictionary<string, object>>();

            var allEdgeRecords = new List<Dictionary<string, object>>();
            var shortList = new List<Dictionary<string, object>>();
            var smallFaceList = new List<Dictionary<string, object>>();
            var acuteList = new List<Dictionary<string, object>>();
            var planarAndSplitFaces = new List<Dictionary<string, object>>();
            var surfCounts = new Dictionary<string, int>();
            var edgeLengthByPtr = new Dictionary<long, double>();
            var faceNormCache = new Dictionary<long, FaceNormCache>();

            long check3Ms = 0, edgesMs = 0, facesMs = 0;

            for (int bi = 0; bi < allBodies.Count; bi++)
            {
                ThrowIfCancelled();
                IBody2 body = allBodies[bi];
                bool isSheet = bi >= solidBodyCount;

                int bFaceCount = 0;
                int bEdgeCount = 0;
                try { bFaceCount = body.GetFaceCount(); } catch { }
                try { bEdgeCount = body.GetEdgeCount(); } catch { }
                totalFaceCount += bFaceCount;
                totalEdgeCount += bEdgeCount;

                var bSummary = new Dictionary<string, object>
                {
                    { "name", body.Name },
                    { "body_type", isSheet ? "SurfaceBody" : "SolidBody" },
                    { "face_count", bFaceCount },
                    { "edge_count", bEdgeCount }
                };

                try
                {
                    double[] mp = body.GetMassProperties(0.0) as double[];
                    if (mp != null && mp.Length >= 5)
                    {
                        double volM3 = isSheet ? 0.0 : mp[3];
                        double areaM2 = mp[4];
                        totalVolumeM3 += volM3;
                        totalSurfaceAreaM2 += areaM2;
                        bSummary["volume_mm3"] = Math.Round(volM3 * 1e9, 2);
                        bSummary["surface_area_mm2"] = Math.Round(areaM2 * 1e6, 2);
                        bSummary["center_mm"] = new double[] { MetersToMm(mp[0]), MetersToMm(mp[1]), MetersToMm(mp[2]) };
                    }
                }
                catch { }

                try
                {
                    double[] box = body.GetBodyBox() as double[];
                    if (box != null && box.Length >= 6)
                    {
                        double[] bMinMm = new double[] { MetersToMm(box[0]), MetersToMm(box[1]), MetersToMm(box[2]) };
                        double[] bMaxMm = new double[] { MetersToMm(box[3]), MetersToMm(box[4]), MetersToMm(box[5]) };
                        bSummary["min_point_mm"] = bMinMm;
                        bSummary["max_point_mm"] = bMaxMm;
                        bSummary["size_x_mm"] = MetersToMm(box[3] - box[0]);
                        bSummary["size_y_mm"] = MetersToMm(box[4] - box[1]);
                        bSummary["size_z_mm"] = MetersToMm(box[5] - box[2]);

                        if (box[0] < gMinX) gMinX = box[0];
                        if (box[1] < gMinY) gMinY = box[1];
                        if (box[2] < gMinZ) gMinZ = box[2];
                        if (box[3] > gMaxX) gMaxX = box[3];
                        if (box[4] > gMaxY) gMaxY = box[4];
                        if (box[5] > gMaxZ) gMaxZ = box[5];
                        hasBounds = true;
                    }
                }
                catch { }

                bodySummaries.Add(bSummary);

                if (includeCheck3)
                {
                    Stopwatch cSw = Stopwatch.StartNew();
                    try
                    {
                        IFaultEntity fe = body.Check3;
                        if (fe != null)
                        {
                            int cnt = fe.Count;
                            totalFaults += cnt;
                            for (int fi = 0; fi < cnt; fi++)
                            {
                                int errCode = 0;
                                string errName = "Unknown";
                                string entType = "Unknown";
                                try
                                {
                                    errCode = fe.get_ErrorCode(fi);
                                    errName = ((swFaultEntityErrorCode_e)errCode).ToString();
                                }
                                catch { }

                                object entObj = null;
                                try { entObj = fe.get_Entity2(fi); } catch { }
                                if (entObj is IFace2 || errName.IndexOf("Face", StringComparison.OrdinalIgnoreCase) >= 0)
                                {
                                    invalidFaceCount++;
                                    entType = "Face";
                                }
                                else if (entObj is IEdge || errName.IndexOf("Edge", StringComparison.OrdinalIgnoreCase) >= 0)
                                {
                                    invalidEdgeCount++;
                                    entType = "Edge";
                                }
                                else
                                {
                                    otherFaultCount++;
                                    if (entObj is IBody2) entType = "Body";
                                    else if (entObj is IVertex) entType = "Vertex";
                                }

                                if (faultDetails.Count < 100)
                                {
                                    faultDetails.Add(new Dictionary<string, object>
                                    {
                                        { "body_index", bi },
                                        { "entity_type", entType },
                                        { "error_code", errCode },
                                        { "error_name", errName }
                                    });
                                }
                            }
                        }
                    }
                    catch { }
                    cSw.Stop();
                    check3Ms += cSw.ElapsedMilliseconds;
                }

                Stopwatch eSw = Stopwatch.StartNew();
                object[] edges = body.GetEdges() as object[];
                if (edges != null)
                {
                    foreach (object eObj in edges)
                    {
                        IEdge edge = eObj as IEdge;
                        if (edge == null) continue;
                        double lenMm;
                        double[] midM;
                        ComputeEdgeLengthAndMidpointMm(edge, out lenMm, out midM);

                        long eKey = GetComObjectKey(edge);
                        if (eKey != 0) edgeLengthByPtr[eKey] = lenMm;

                        double[] midMm = midM != null
                            ? new double[] { MetersToMm(midM[0]), MetersToMm(midM[1]), MetersToMm(midM[2]) }
                            : new double[] { 0, 0, 0 };

                        if (lenMm > 0 && lenMm < globalMinEdgeMm) globalMinEdgeMm = lenMm;
                        if (lenMm < 1.0) edgesBelow1++;
                        if (lenMm < 2.0) edgesBelow2++;

                        var eRec = new Dictionary<string, object>
                        {
                            { "length_mm", Math.Round(lenMm, 4) },
                            { "midpoint_mm", midMm }
                        };
                        allEdgeRecords.Add(eRec);

                        if (lenMm < minEdgeThresholdMm)
                        {
                            edgesBelowThresh++;
                            shortList.Add(eRec);
                        }

                        int adjCount = 0;
                        if (includeDihedralAngles)
                        {
                            double angDeg = ComputeEdgeInteriorAngleDegFast(edge, midM, faceNormCache, out adjCount);
                            if (adjCount < 2) openBoundaryEdgeCount++;
                            if (angDeg >= 0.0)
                            {
                                if (angDeg < 175.0) sharpEdges++;
                                if (angDeg < globalMinDihedralDeg) globalMinDihedralDeg = angDeg;
                                if (angDeg < acuteAngleThresholdDeg)
                                {
                                    acuteEdges++;
                                    acuteList.Add(new Dictionary<string, object>
                                    {
                                        { "interior_angle_deg", Math.Round(angDeg, 2) },
                                        { "length_mm", Math.Round(lenMm, 3) },
                                        { "midpoint_mm", midMm }
                                    });
                                }
                            }
                        }
                        else
                        {
                            try
                            {
                                object[] adjFaces = edge.GetTwoAdjacentFaces2() as object[];
                                if (adjFaces != null)
                                {
                                    if (adjFaces.Length > 0 && adjFaces[0] as IFace2 != null) adjCount++;
                                    if (adjFaces.Length > 1 && adjFaces[1] as IFace2 != null) adjCount++;
                                }
                            }
                            catch { }
                            if (adjCount < 2) openBoundaryEdgeCount++;
                        }
                    }
                }
                eSw.Stop();
                edgesMs += eSw.ElapsedMilliseconds;

                Stopwatch fSw = Stopwatch.StartNew();
                object[] faces = body.GetFaces() as object[];
                if (faces != null)
                {
                    for (int fi = 0; fi < faces.Length; fi++)
                    {
                        IFace2 face = faces[fi] as IFace2;
                        if (face == null) continue;
                        double areaMm2 = face.GetArea() * 1e6;
                        if (areaMm2 < globalMinFaceAreaMm2) globalMinFaceAreaMm2 = areaMm2;
                        if (areaMm2 < 50.0) facesBelow50++;

                        string st = "Other";
                        ISurface surf = null;
                        try
                        {
                            surf = face.GetSurface() as ISurface;
                            if (surf != null)
                            {
                                if (surf.IsPlane()) st = "Plane";
                                else if (surf.IsCylinder()) st = "Cylinder";
                                else if (surf.IsTorus()) st = "Torus";
                                else if (surf.IsCone()) st = "Cone";
                                else if (surf.IsSphere()) st = "Sphere";
                                else st = "BSplineSurface";
                            }
                        }
                        catch { }
                        if (!surfCounts.ContainsKey(st)) surfCounts[st] = 0;
                        surfCounts[st]++;

                        string featName = "";
                        try
                        {
                            IFeature ff = face.GetFeature() as IFeature;
                            if (ff != null) featName = ff.Name ?? "";
                        }
                        catch { }

                        bool isSmall = areaMm2 < minFaceAreaThresholdMm2;
                        bool isSplitOrPlanar = includePlanarAndSplitFaces &&
                            (st == "Plane" || featName.IndexOf("Split", StringComparison.OrdinalIgnoreCase) >= 0);

                        if (isSmall || isSplitOrPlanar)
                        {
                            double[] fbox = null;
                            try { fbox = face.GetBox() as double[]; } catch { }
                            double[] bMinMm = (fbox != null && fbox.Length >= 6)
                                ? new double[] { MetersToMm(fbox[0]), MetersToMm(fbox[1]), MetersToMm(fbox[2]) }
                                : new double[] { 0.0, 0.0, 0.0 };
                            double[] bMaxMm = (fbox != null && fbox.Length >= 6)
                                ? new double[] { MetersToMm(fbox[3]), MetersToMm(fbox[4]), MetersToMm(fbox[5]) }
                                : new double[] { 0.0, 0.0, 0.0 };

                            double[] centerMm;
                            double[] outNormal;
                            ComputeFastFaceCenterAndNormal(face, surf, st, bMinMm, bMaxMm, out centerMm, out outNormal);

                            int faceId = 0;
                            try { faceId = face.GetFaceId(); } catch { }

                            if (isSmall)
                            {
                                facesBelowThresh++;
                                smallFaceList.Add(new Dictionary<string, object>
                                {
                                    { "index", fi },
                                    { "face_id", faceId },
                                    { "area_mm2", Math.Round(areaMm2, 4) },
                                    { "surface_type", st },
                                    { "feature_name", featName },
                                    { "center_mm", centerMm }
                                });
                            }

                            if (isSplitOrPlanar)
                            {
                                double minFaceEdgeMm = double.MaxValue;
                                try
                                {
                                    object[] fEdges = face.GetEdges() as object[];
                                    if (fEdges != null)
                                    {
                                        foreach (object feObj in fEdges)
                                        {
                                            IEdge fEdge = feObj as IEdge;
                                            if (fEdge == null) continue;
                                            long ek = GetComObjectKey(fEdge);
                                            double elen;
                                            if (ek != 0 && edgeLengthByPtr.TryGetValue(ek, out elen))
                                            {
                                                if (elen < minFaceEdgeMm) minFaceEdgeMm = elen;
                                            }
                                            else
                                            {
                                                double[] dummyMid;
                                                ComputeEdgeLengthAndMidpointMm(fEdge, out elen, out dummyMid);
                                                if (elen < minFaceEdgeMm) minFaceEdgeMm = elen;
                                            }
                                        }
                                    }
                                }
                                catch { }

                                var pRec = new Dictionary<string, object>
                                {
                                    { "index", fi },
                                    { "face_id", faceId },
                                    { "surface_type", st },
                                    { "feature_name", featName },
                                    { "area_mm2", Math.Round(areaMm2, 3) },
                                    { "center_mm", centerMm },
                                    { "normal", outNormal },
                                    { "min_edge_length_mm", minFaceEdgeMm < 1e12 ? Math.Round(minFaceEdgeMm, 4) : 0.0 },
                                    { "bbox_min_mm", bMinMm },
                                    { "bbox_max_mm", bMaxMm }
                                };
                                if (allBodies.Count > 1) pRec["body_index"] = bi;
                                planarAndSplitFaces.Add(pRec);
                            }
                        }
                    }
                }
                fSw.Stop();
                facesMs += fSw.ElapsedMilliseconds;
            }

            allEdgeRecords.Sort((a, b) => Convert.ToDouble(a["length_mm"]).CompareTo(Convert.ToDouble(b["length_mm"])));
            shortList.Sort((a, b) => Convert.ToDouble(a["length_mm"]).CompareTo(Convert.ToDouble(b["length_mm"])));
            smallFaceList.Sort((a, b) => Convert.ToDouble(a["area_mm2"]).CompareTo(Convert.ToDouble(b["area_mm2"])));
            acuteList.Sort((a, b) => Convert.ToDouble(a["interior_angle_deg"]).CompareTo(Convert.ToDouble(b["interior_angle_deg"])));

            int shortLimit = maxItems > 0 ? Math.Min(maxItems, shortList.Count) : shortList.Count;
            int smallLimit = maxItems > 0 ? Math.Min(maxItems, smallFaceList.Count) : smallFaceList.Count;
            int acuteLimit = maxItems > 0 ? Math.Min(maxItems, acuteList.Count) : acuteList.Count;

            var geoSummary = new Dictionary<string, object>
            {
                { "solid_body_count", solidBodyCount },
                { "surface_body_count", surfaceBodyCount },
                { "bodies", bodySummaries },
                { "volume_mm3", Math.Round(totalVolumeM3 * 1e9, 2) },
                { "volume_m3", Math.Round(totalVolumeM3, 6) },
                { "surface_area_mm2", Math.Round(totalSurfaceAreaM2 * 1e6, 2) },
                { "surface_area_m2", Math.Round(totalSurfaceAreaM2, 6) }
            };
            if (hasBounds)
            {
                geoSummary["min_point_mm"] = new double[] { MetersToMm(gMinX), MetersToMm(gMinY), MetersToMm(gMinZ) };
                geoSummary["max_point_mm"] = new double[] { MetersToMm(gMaxX), MetersToMm(gMaxY), MetersToMm(gMaxZ) };
                geoSummary["exact_size_x_mm"] = MetersToMm(gMaxX - gMinX);
                geoSummary["exact_size_y_mm"] = MetersToMm(gMaxY - gMinY);
                geoSummary["exact_size_z_mm"] = MetersToMm(gMaxZ - gMinZ);
            }

            totalSw.Stop();

            var res = new Dictionary<string, object>
            {
                { "success", true },
                { "solid_body_count", solidBodyCount },
                { "surface_body_count", surfaceBodyCount },
                { "total_face_count", totalFaceCount },
                { "total_edge_count", totalEdgeCount },
                { "total_volume_m3", Math.Round(totalVolumeM3, 6) },
                { "total_surface_area_m2", Math.Round(totalSurfaceAreaM2, 6) },
                { "bbox_min_mm", hasBounds ? new double[] { MetersToMm(gMinX), MetersToMm(gMinY), MetersToMm(gMinZ) } : new double[] { 0, 0, 0 } },
                { "bbox_max_mm", hasBounds ? new double[] { MetersToMm(gMaxX), MetersToMm(gMaxY), MetersToMm(gMaxZ) } : new double[] { 0, 0, 0 } },
                { "check3_executed", includeCheck3 },
                { "check3_fault_count", totalFaults },
                { "invalid_face_count", invalidFaceCount },
                { "invalid_edge_count", invalidEdgeCount },
                { "other_fault_count", otherFaultCount },
                { "open_boundary_edge_count", openBoundaryEdgeCount },
                { "open_surface_count", surfaceBodyCount },
                { "fault_details", faultDetails },
                { "min_edge_length_mm", globalMinEdgeMm < 1e12 ? Math.Round(globalMinEdgeMm, 4) : 0.0 },
                { "edges_below_1mm", edgesBelow1 },
                { "edges_below_2mm", edgesBelow2 },
                { "edges_below_threshold", edgesBelowThresh },
                { "shortest_10_edges", allEdgeRecords.GetRange(0, Math.Min(10, allEdgeRecords.Count)) },
                { "min_face_area_mm2", globalMinFaceAreaMm2 < 1e12 ? Math.Round(globalMinFaceAreaMm2, 4) : 0.0 },
                { "faces_below_50mm2", facesBelow50 },
                { "faces_below_threshold", facesBelowThresh },
                { "min_dihedral_angle_deg", Math.Round(globalMinDihedralDeg, 2) },
                { "sharp_edges_count", sharpEdges },
                { "acute_edges_below_threshold", acuteEdges },
                { "surface_types", surfCounts },
                { "worst_short_edges", shortList.GetRange(0, shortLimit) },
                { "worst_small_faces", smallFaceList.GetRange(0, smallLimit) },
                { "worst_acute_edges", acuteList.GetRange(0, acuteLimit) },
                { "geometry_summary", geoSummary },
                {
                    "timing_ms", new Dictionary<string, object>
                    {
                        { "check3_ms", check3Ms },
                        { "edges_ms", edgesMs },
                        { "faces_ms", facesMs },
                        { "total_ms", totalSw.ElapsedMilliseconds }
                    }
                }
            };
            if (includePlanarAndSplitFaces)
            {
                res["planar_and_split_faces_count"] = planarAndSplitFaces.Count;
                res["planar_and_split_faces"] = planarAndSplitFaces;
            }
            return res;
        }

        // 7b7. Capture multi-angle PNG screenshots of the active SolidWorks viewport
        public Dictionary<string, object> CaptureViews(
            string outputDir,
            string prefix,
            List<string> views,
            int width,
            int height)
        {
            ISldWorks app = GetConnectedApp(false, true);
            IModelDoc2 doc = (IModelDoc2)app.ActiveDoc;
            if (doc == null) throw new InvalidOperationException("Aktif SolidWorks belgesi yok.");

            string dir = string.IsNullOrWhiteSpace(outputDir) ? Path.Combine(_workspaceRoot, "logs") : outputDir.Trim();
            if (!Path.IsPathRooted(dir))
            {
                dir = Path.GetFullPath(Path.Combine(_workspaceRoot, dir));
            }
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            string pfx = string.IsNullOrWhiteSpace(prefix) ? "view" : prefix.Trim();
            int w = width > 100 ? width : 1400;
            int h = height > 100 ? height : 950;
            if (views == null || views.Count == 0)
            {
                views = new List<string> { "isometric", "right", "top", "front" };
            }

            var saved = new List<string>();
            doc.ClearSelection2(true);
            foreach (string vRaw in views)
            {
                string vn = (vRaw ?? "isometric").Trim().ToLowerInvariant();
                string swViewName = "*Isometric";
                int swViewEnum = (int)swStandardViews_e.swIsometricView;
                if (vn == "right") { swViewName = "*Right"; swViewEnum = (int)swStandardViews_e.swRightView; }
                else if (vn == "left") { swViewName = "*Left"; swViewEnum = (int)swStandardViews_e.swLeftView; }
                else if (vn == "top") { swViewName = "*Top"; swViewEnum = (int)swStandardViews_e.swTopView; }
                else if (vn == "front") { swViewName = "*Front"; swViewEnum = (int)swStandardViews_e.swFrontView; }
                else if (vn == "back") { swViewName = "*Back"; swViewEnum = (int)swStandardViews_e.swBackView; }
                else if (vn == "bottom") { swViewName = "*Bottom"; swViewEnum = (int)swStandardViews_e.swBottomView; }

                doc.ShowNamedView2(swViewName, swViewEnum);
                doc.ViewZoomtofit2();
                doc.GraphicsRedraw2();
                string bmpPath = Path.Combine(dir, pfx + "_" + vn + ".bmp");
                string pngPath = Path.Combine(dir, pfx + "_" + vn + ".png");
                doc.SaveBMP(bmpPath, w, h);
                if (File.Exists(bmpPath))
                {
                    try
                    {
                        using (var bmp = new System.Drawing.Bitmap(bmpPath))
                        {
                            bmp.Save(pngPath, System.Drawing.Imaging.ImageFormat.Png);
                        }
                        File.Delete(bmpPath);
                        saved.Add(pngPath);
                    }
                    catch
                    {
                        saved.Add(bmpPath);
                    }
                }
            }
            doc.ShowNamedView2("*Isometric", (int)swStandardViews_e.swIsometricView);
            doc.ViewZoomtofit2();

            return new Dictionary<string, object>
            {
                { "success", saved.Count > 0 },
                { "status", saved.Count > 0 ? "Basarili" : "Sorunlu" },
                { "saved_paths", saved }
            };
        }

        // 7b8. Hide all reference planes and visible sketches in the active document for a clean viewport
        public Dictionary<string, object> HideReferenceGeometry()
        {
            ISldWorks app = GetConnectedApp(false, true);
            IModelDoc2 doc = (IModelDoc2)app.ActiveDoc;
            if (doc == null) throw new InvalidOperationException("Aktif SolidWorks belgesi yok.");

            int hiddenPlanes = 0;
            int hiddenSketches = 0;
            IFeature feat = (IFeature)doc.FirstFeature();
            while (feat != null)
            {
                string fType = feat.GetTypeName2() ?? "";
                if (string.Equals(fType, "RefPlane", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        doc.ClearSelection2(true);
                        if (feat.Select2(false, 0))
                        {
                            doc.BlankRefGeom();
                            hiddenPlanes++;
                        }
                    }
                    catch { }
                }
                else if (string.Equals(fType, "ProfileFeature", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(fType, "3DProfileFeature", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        doc.ClearSelection2(true);
                        if (feat.Select2(false, 0))
                        {
                            doc.BlankSketch();
                            hiddenSketches++;
                        }
                    }
                    catch { }
                }
                feat = (IFeature)feat.GetNextFeature();
            }
            doc.ClearSelection2(true);
            doc.ShowNamedView2("*Isometric", (int)swStandardViews_e.swIsometricView);
            doc.ViewZoomtofit2();
            doc.GraphicsRedraw2();

            return new Dictionary<string, object>
            {
                { "success", true },
                { "status", "Basarili" },
                { "hidden_planes", hiddenPlanes },
                { "hidden_sketches", hiddenSketches }
            };
        }

        // 7b9. Inspect B-Rep faces (surface type, area, trimmed tessellation bounds, point on face, outward normal, owning feature)
        public Dictionary<string, object> InspectFaces(
            double minAreaMm2 = 0.0,
            string surfaceTypeFilter = null,
            string featureNameContains = null,
            double[] normalFilter = null,
            double minNormalDot = 0.5,
            double[] bboxMinMm = null,
            double[] bboxMaxMm = null,
            bool includeSamples = false,
            bool includeTess = false)
        {
            Stopwatch sw = Stopwatch.StartNew();
            ISldWorks app;
            IModelDoc2 doc = GetActiveDocChecked(out app, (int)swDocumentTypes_e.swDocPART);
            if (doc.SketchManager.ActiveSketch != null)
            {
                doc.SketchManager.InsertSketch(true);
            }
            Logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "InspectFaces called: minArea={0}, surf={1}, feat={2}, samples={3}, tess={4}",
                minAreaMm2, surfaceTypeFilter ?? "", featureNameContains ?? "", includeSamples, includeTess));

            IPartDoc part = (IPartDoc)doc;
            object[] solidBodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            object[] sheetBodies = part.GetBodies2((int)swBodyType_e.swSheetBody, true) as object[];
            int solidCount = solidBodies != null ? solidBodies.Length : 0;
            int surfaceCount = sheetBodies != null ? sheetBodies.Length : 0;

            double[] reqNorm = null;
            if (normalFilter != null && normalFilter.Length >= 3)
            {
                double nLen = Math.Sqrt(normalFilter[0] * normalFilter[0] + normalFilter[1] * normalFilter[1] + normalFilter[2] * normalFilter[2]);
                if (nLen > 1e-9)
                {
                    reqNorm = new double[] { normalFilter[0] / nLen, normalFilter[1] / nLen, normalFilter[2] / nLen };
                }
            }

            var facesOut = new List<Dictionary<string, object>>();
            int totalFaces = 0;

            if (solidBodies != null)
            {
                for (int bi = 0; bi < solidBodies.Length; bi++)
                {
                    ThrowIfCancelled();
                    IBody2 body = solidBodies[bi] as IBody2;
                    if (body == null) continue;
                    object[] rawFaces = body.GetFaces() as object[];
                    if (rawFaces == null) continue;
                    totalFaces += rawFaces.Length;

                    for (int fi = 0; fi < rawFaces.Length; fi++)
                    {
                        if ((fi & 63) == 0) ThrowIfCancelled();
                        IFace2 face = rawFaces[fi] as IFace2;
                        if (face == null) continue;
                        Dictionary<string, object> fInfo = BuildFaceInspectionDict(face, fi, includeSamples, includeTess || includeSamples);
                        double area = Convert.ToDouble(fInfo["area_mm2"], CultureInfo.InvariantCulture);
                        if (area < minAreaMm2) continue;

                        string st = Convert.ToString(fInfo["surface_type"]);
                        if (!string.IsNullOrWhiteSpace(surfaceTypeFilter) &&
                            st.IndexOf(surfaceTypeFilter.Trim(), StringComparison.OrdinalIgnoreCase) < 0)
                        {
                            continue;
                        }

                        string featName = Convert.ToString(fInfo["feature_name"]);
                        if (!string.IsNullOrWhiteSpace(featureNameContains) &&
                            featName.IndexOf(featureNameContains.Trim(), StringComparison.OrdinalIgnoreCase) < 0)
                        {
                            continue;
                        }

                        if (reqNorm != null)
                        {
                            double[] fn = fInfo["normal"] as double[];
                            if (fn == null || fn.Length < 3) continue;
                            double dot = fn[0] * reqNorm[0] + fn[1] * reqNorm[1] + fn[2] * reqNorm[2];
                            if (dot < minNormalDot) continue;
                        }

                        if (bboxMinMm != null && bboxMinMm.Length >= 3 && bboxMaxMm != null && bboxMaxMm.Length >= 3)
                        {
                            double[] tmin = fInfo["tess_min_mm"] as double[];
                            double[] tmax = fInfo["tess_max_mm"] as double[];
                            if (tmin != null && tmax != null)
                            {
                                if (tmax[0] < bboxMinMm[0] || tmin[0] > bboxMaxMm[0] ||
                                    tmax[1] < bboxMinMm[1] || tmin[1] > bboxMaxMm[1] ||
                                    tmax[2] < bboxMinMm[2] || tmin[2] > bboxMaxMm[2])
                                {
                                    continue;
                                }
                            }
                        }

                        if (solidCount > 1) fInfo["body_index"] = bi;
                        facesOut.Add(fInfo);
                    }
                }
            }

            return new Dictionary<string, object>
            {
                { "success", true },
                { "status", "Basarili" },
                { "solid_body_count", solidCount },
                { "surface_body_count", surfaceCount },
                { "total_face_count", totalFaces },
                { "returned_face_count", facesOut.Count },
                { "faces", facesOut },
                { "geometry_summary", GetSolidGeometrySummary(doc) }
            };
        }

        private static Dictionary<string, object> BuildFaceInspectionDict(
            IFace2 face,
            int faceIndex,
            bool includeSamples,
            bool includeTess = true)
        {
            double areaMm2 = Math.Round(face.GetArea() * 1e6, 3);
            int faceId = 0;
            try { faceId = face.GetFaceId(); } catch { }
            string st = "Other";
            ISurface surf = null;
            try
            {
                surf = face.GetSurface() as ISurface;
                if (surf != null)
                {
                    if (surf.IsPlane()) st = "Plane";
                    else if (surf.IsCylinder()) st = "Cylinder";
                    else if (surf.IsTorus()) st = "Torus";
                    else if (surf.IsCone()) st = "Cone";
                    else if (surf.IsSphere()) st = "Sphere";
                    else st = "BSplineSurface";
                }
            }
            catch { }

            string featName = "";
            try
            {
                IFeature f = face.GetFeature() as IFeature;
                if (f != null) featName = f.Name ?? "";
            }
            catch { }

            double[] fBox = null;
            try { fBox = face.GetBox() as double[]; } catch { }
            double[] bboxMinMm = (fBox != null && fBox.Length >= 6)
                ? new double[] { MetersToMm(fBox[0]), MetersToMm(fBox[1]), MetersToMm(fBox[2]) }
                : new double[] { 0.0, 0.0, 0.0 };
            double[] bboxMaxMm = (fBox != null && fBox.Length >= 6)
                ? new double[] { MetersToMm(fBox[3]), MetersToMm(fBox[4]), MetersToMm(fBox[5]) }
                : new double[] { 0.0, 0.0, 0.0 };

            if (!includeTess && !includeSamples)
            {
                double[] fastCenterMm;
                double[] fastNormal;
                ComputeFastFaceCenterAndNormal(face, surf, st, bboxMinMm, bboxMaxMm, out fastCenterMm, out fastNormal);
                return new Dictionary<string, object>
                {
                    { "index", faceIndex },
                    { "face_id", faceId },
                    { "surface_type", st },
                    { "area_mm2", areaMm2 },
                    { "feature_name", featName },
                    { "bbox_min_mm", bboxMinMm },
                    { "bbox_max_mm", bboxMaxMm },
                    { "tess_min_mm", bboxMinMm },
                    { "tess_max_mm", bboxMaxMm },
                    { "center_mm", fastCenterMm },
                    { "normal", fastNormal }
                };
            }

            double tMinX = double.MaxValue, tMinY = double.MaxValue, tMinZ = double.MaxValue;
            double tMaxX = double.MinValue, tMaxY = double.MinValue, tMaxZ = double.MinValue;
            double bestTriCx = 0.0, bestTriCy = 0.0, bestTriCz = 0.0;
            double[] bestTriNorm = null;
            double maxTriArea = -1.0;
            var samplePts = new List<double[]>();

            try
            {
                float[] tris = face.GetTessTriangles(true) as float[];
                float[] norms = face.GetTessNorms() as float[];
                if (tris != null && tris.Length >= 9)
                {
                    int triCount = tris.Length / 9;
                    var uniqVerts = new List<double[]>();
                    for (int t = 0; t < triCount; t++)
                    {
                        int b = t * 9;
                        double x0 = tris[b], y0 = tris[b + 1], z0 = tris[b + 2];
                        double x1 = tris[b + 3], y1 = tris[b + 4], z1 = tris[b + 5];
                        double x2 = tris[b + 6], y2 = tris[b + 7], z2 = tris[b + 8];

                        double[] xs = new double[] { x0, x1, x2 };
                        double[] ys = new double[] { y0, y1, y2 };
                        double[] zs = new double[] { z0, z1, z2 };
                        for (int k = 0; k < 3; k++)
                        {
                            if (xs[k] < tMinX) tMinX = xs[k];
                            if (ys[k] < tMinY) tMinY = ys[k];
                            if (zs[k] < tMinZ) tMinZ = zs[k];
                            if (xs[k] > tMaxX) tMaxX = xs[k];
                            if (ys[k] > tMaxY) tMaxY = ys[k];
                            if (zs[k] > tMaxZ) tMaxZ = zs[k];
                        }

                        if (includeSamples)
                        {
                            uniqVerts.Add(new double[] { x0, y0, z0 });
                            uniqVerts.Add(new double[] { x1, y1, z1 });
                            uniqVerts.Add(new double[] { x2, y2, z2 });
                        }

                        double ux = x1 - x0, uy = y1 - y0, uz = z1 - z0;
                        double vx = x2 - x0, vy = y2 - y0, vz = z2 - z0;
                        double cx = uy * vz - uz * vy;
                        double cy = uz * vx - ux * vz;
                        double cz = ux * vy - uy * vx;
                        double triArea = Math.Sqrt(cx * cx + cy * cy + cz * cz);
                        if (triArea > maxTriArea)
                        {
                            maxTriArea = triArea;
                            bestTriCx = (x0 + x1 + x2) / 3.0;
                            bestTriCy = (y0 + y1 + y2) / 3.0;
                            bestTriCz = (z0 + z1 + z2) / 3.0;
                            if (norms != null && norms.Length >= b + 9)
                            {
                                double nx = (norms[b] + norms[b + 3] + norms[b + 6]) / 3.0;
                                double ny = (norms[b + 1] + norms[b + 4] + norms[b + 7]) / 3.0;
                                double nz = (norms[b + 2] + norms[b + 5] + norms[b + 8]) / 3.0;
                                double nLen = Math.Sqrt(nx * nx + ny * ny + nz * nz);
                                if (nLen > 1e-9)
                                {
                                    bestTriNorm = new double[] { nx / nLen, ny / nLen, nz / nLen };
                                }
                            }
                            if (bestTriNorm == null && triArea > 1e-12)
                            {
                                bestTriNorm = new double[] { cx / triArea, cy / triArea, cz / triArea };
                            }
                        }
                    }

                    if (includeSamples && uniqVerts.Count > 0)
                    {
                        int step = Math.Max(1, uniqVerts.Count / 24);
                        for (int idx = 0; idx < uniqVerts.Count && samplePts.Count < 24; idx += step)
                        {
                            double[] pt = uniqVerts[idx];
                            samplePts.Add(new double[] { MetersToMm(pt[0]), MetersToMm(pt[1]), MetersToMm(pt[2]) });
                        }
                    }
                }
            }
            catch { }

            double[] centerM = maxTriArea > 0.0
                ? new double[] { bestTriCx, bestTriCy, bestTriCz }
                : new double[] { MmToMeters(0.5 * (bboxMinMm[0] + bboxMaxMm[0])), MmToMeters(0.5 * (bboxMinMm[1] + bboxMaxMm[1])), MmToMeters(0.5 * (bboxMinMm[2] + bboxMaxMm[2])) };

            try
            {
                double[] cp = face.GetClosestPointOn(centerM[0], centerM[1], centerM[2]) as double[];
                if (cp != null && cp.Length >= 3)
                {
                    centerM = new double[] { cp[0], cp[1], cp[2] };
                }
            }
            catch { }

            double[] outNormal = null;
            if (surf != null && surf.IsPlane())
            {
                try
                {
                    double[] fn = face.Normal as double[];
                    if (fn != null && fn.Length >= 3)
                    {
                        outNormal = new double[] { fn[0], fn[1], fn[2] };
                        Normalize3D(outNormal);
                    }
                }
                catch { }
            }
            if (outNormal == null && bestTriNorm != null)
            {
                outNormal = bestTriNorm;
            }
            if (outNormal == null)
            {
                outNormal = EvaluateFaceNormalAtPoint(face, centerM) ?? new double[] { 0.0, 0.0, 0.0 };
            }

            double[] tessMinMm = (tMaxX >= tMinX)
                ? new double[] { MetersToMm(tMinX), MetersToMm(tMinY), MetersToMm(tMinZ) }
                : bboxMinMm;
            double[] tessMaxMm = (tMaxX >= tMinX)
                ? new double[] { MetersToMm(tMaxX), MetersToMm(tMaxY), MetersToMm(tMaxZ) }
                : bboxMaxMm;

            var d = new Dictionary<string, object>
            {
                { "index", faceIndex },
                { "face_id", faceId },
                { "surface_type", st },
                { "area_mm2", areaMm2 },
                { "feature_name", featName },
                { "bbox_min_mm", bboxMinMm },
                { "bbox_max_mm", bboxMaxMm },
                { "tess_min_mm", tessMinMm },
                { "tess_max_mm", tessMaxMm },
                { "center_mm", new double[] { MetersToMm(centerM[0]), MetersToMm(centerM[1]), MetersToMm(centerM[2]) } },
                { "normal", new double[] { Math.Round(outNormal[0], 4), Math.Round(outNormal[1], 4), Math.Round(outNormal[2], 4) } }
            };
            if (includeSamples && samplePts.Count > 0)
            {
                d["samples_mm"] = samplePts;
            }
            return d;
        }

        // 7b10. Split Line Projection (Insert > Curve > Split Line > Projection) on specific target faces
        public Dictionary<string, object> SplitLineProject(
            string sketchName,
            List<double[]> facePointsMm,
            List<int> faceIndices,
            bool singleDirection = true,
            bool? flipDirection = null,
            string featureName = null,
            double maxFaceDistMm = 15.0)
        {
            if (string.IsNullOrWhiteSpace(sketchName))
            {
                throw new ArgumentException("sketch_name belirtilmelidir.");
            }
            if ((facePointsMm == null || facePointsMm.Count == 0) && (faceIndices == null || faceIndices.Count == 0))
            {
                throw new ArgumentException("face_points_mm veya face_indices belirtilmelidir.");
            }

            ISldWorks app = GetConnectedApp(false, true);
            IModelDoc2 doc = (IModelDoc2)app.ActiveDoc;
            if (doc == null || doc.GetType() != (int)swDocumentTypes_e.swDocPART)
            {
                throw new InvalidOperationException("Aktif bir Parca (Part) belgesi yok.");
            }
            if (doc.SketchManager.ActiveSketch != null)
            {
                doc.SketchManager.InsertSketch(true);
            }

            IFeature sketchFeat = FindFeatureByName(doc, sketchName.Trim());
            if (sketchFeat == null)
            {
                throw new InvalidOperationException("Eskiz bulunamadi (veya zaten tuketilmis): " + sketchName);
            }

            IPartDoc part = (IPartDoc)doc;
            object[] bodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            if (bodies == null || bodies.Length == 0)
            {
                throw new InvalidOperationException("Aktif parcada kati govde yok.");
            }
            IBody2 body = bodies[0] as IBody2;
            object[] rawFaces = body.GetFaces() as object[];
            if (rawFaces == null || rawFaces.Length == 0)
            {
                throw new InvalidOperationException("Govdede B-Rep yuzeyi bulunamadi.");
            }

            var targetFaces = new List<IFace2>();
            var targetFaceDetails = new List<Dictionary<string, object>>();

            if (faceIndices != null)
            {
                foreach (int idx in faceIndices)
                {
                    if (idx < 0 || idx >= rawFaces.Length)
                    {
                        throw new ArgumentException("Gecersiz face_index: " + idx);
                    }
                    IFace2 f = rawFaces[idx] as IFace2;
                    if (f != null && !ContainsFaceRef(targetFaces, f))
                    {
                        targetFaces.Add(f);
                        targetFaceDetails.Add(BuildFaceInspectionDict(f, idx, false));
                    }
                }
            }

            if (facePointsMm != null)
            {
                foreach (double[] ptMm in facePointsMm)
                {
                    if (ptMm == null || ptMm.Length < 3) continue;
                    double tx = MmToMeters(ptMm[0]);
                    double ty = MmToMeters(ptMm[1]);
                    double tz = MmToMeters(ptMm[2]);

                    IFace2 bestFace = null;
                    int bestIdx = -1;
                    double bestDistM = double.MaxValue;

                    for (int i = 0; i < rawFaces.Length; i++)
                    {
                        IFace2 f = rawFaces[i] as IFace2;
                        if (f == null) continue;
                        try
                        {
                            double[] cp = f.GetClosestPointOn(tx, ty, tz) as double[];
                            if (cp != null && cp.Length >= 3)
                            {
                                double d = Math.Sqrt(Math.Pow(cp[0] - tx, 2) + Math.Pow(cp[1] - ty, 2) + Math.Pow(cp[2] - tz, 2));
                                if (d < bestDistM)
                                {
                                    bestDistM = d;
                                    bestFace = f;
                                    bestIdx = i;
                                }
                            }
                        }
                        catch { }
                    }

                    double bestDistMm = MetersToMm(bestDistM);
                    if (bestFace == null || bestDistMm > maxFaceDistMm)
                    {
                        throw new InvalidOperationException(string.Format(
                            CultureInfo.InvariantCulture,
                            "Nokta [{0:F2}, {1:F2}, {2:F2}] mm yakininda ({3:F1} mm icinde) yuzey bulunamadi (en yakin={4:F2} mm).",
                            ptMm[0], ptMm[1], ptMm[2], maxFaceDistMm, bestDistMm));
                    }

                    if (!ContainsFaceRef(targetFaces, bestFace))
                    {
                        targetFaces.Add(bestFace);
                        var det = BuildFaceInspectionDict(bestFace, bestIdx, false);
                        det["match_dist_mm"] = bestDistMm;
                        targetFaceDetails.Add(det);
                    }
                }
            }

            if (targetFaces.Count == 0)
            {
                throw new InvalidOperationException("Split Line icin hicbir hedef yuzey secilemedi.");
            }

            int faceCountBefore = body.GetFaceCount();

            // Determine initial FlipDir from sketch plane normal vs vector to target face center
            bool initialFlip = false;
            if (flipDirection.HasValue)
            {
                initialFlip = flipDirection.Value;
            }
            else
            {
                try
                {
                    ISketch sk = sketchFeat.GetSpecificFeature2() as ISketch;
                    IMathUtility mathUtil = app.GetMathUtility() as IMathUtility;
                    IMathTransform skToModel = sk != null && sk.ModelToSketchTransform != null ? sk.ModelToSketchTransform.Inverse() as IMathTransform : null;
                    if (skToModel != null && mathUtil != null)
                    {
                        double[] skOrigM = TransformPoint(mathUtil, skToModel, new double[] { 0.0, 0.0, 0.0 });
                        double[] skNorm = TransformUnitVector(mathUtil, skToModel, new double[] { 0.0, 0.0, 1.0 });
                        double[] fcMm = targetFaceDetails[0]["center_mm"] as double[];
                        double dx = MmToMeters(fcMm[0]) - skOrigM[0];
                        double dy = MmToMeters(fcMm[1]) - skOrigM[1];
                        double dz = MmToMeters(fcMm[2]) - skOrigM[2];
                        double dot = skNorm[0] * dx + skNorm[1] * dy + skNorm[2] * dz;
                        // SolidWorks InsertSplitLineProject: FlipDir=true projects along sketch normal, false opposite
                        initialFlip = dot >= 0.0;
                    }
                }
                catch { }
            }

            bool[] flipAttempts = (!flipDirection.HasValue && singleDirection)
                ? new bool[] { initialFlip, !initialFlip }
                : new bool[] { initialFlip };

            IFeature createdSplitFeat = null;
            bool usedFlip = initialFlip;
            int faceCountAfter = faceCountBefore;
            int errCode = -1;
            bool isWarn = false;

            foreach (bool tryFlip in flipAttempts)
            {
                var beforeFeatSet = new HashSet<IFeature>();
                IFeature fWalk = (IFeature)doc.FirstFeature();
                while (fWalk != null)
                {
                    beforeFeatSet.Add(fWalk);
                    fWalk = (IFeature)fWalk.GetNextFeature();
                }

                doc.ClearSelection2(true);
                ISelectionMgr selMgr = (ISelectionMgr)doc.SelectionManager;
                SelectData sdFace = selMgr.CreateSelectData();
                if (sdFace != null) sdFace.Mark = 1;

                for (int i = 0; i < targetFaces.Count; i++)
                {
                    ((IEntity)targetFaces[i]).Select4(i > 0, sdFace);
                }
                int selectedFaceCount = selMgr.GetSelectedObjectCount2(1);
                if (selectedFaceCount != targetFaces.Count)
                {
                    doc.ClearSelection2(true);
                    throw new InvalidOperationException(string.Format(
                        CultureInfo.InvariantCulture,
                        "Hedef yuzeylerin tamami secilemedi ({0}/{1}).",
                        selectedFaceCount, targetFaces.Count));
                }

                bool skSel = doc.Extension.SelectByID2(sketchFeat.Name, "SKETCH", 0.0, 0.0, 0.0, true, 4, null, 0);
                if (!skSel || selMgr.GetSelectedObjectCount2(4) == 0)
                {
                    skSel = sketchFeat.Select2(true, 4);
                }
                if (!skSel)
                {
                    doc.ClearSelection2(true);
                    throw new InvalidOperationException("Eskiz Mark=4 ile secilemedi: " + sketchFeat.Name);
                }

                doc.InsertSplitLineProject(singleDirection, tryFlip);
                doc.ClearSelection2(true);
                doc.ForceRebuild3(false);

                IFeature newFeat = null;
                IFeature fAfter = (IFeature)doc.FirstFeature();
                while (fAfter != null)
                {
                    if (!beforeFeatSet.Contains(fAfter))
                    {
                        newFeat = fAfter;
                    }
                    fAfter = (IFeature)fAfter.GetNextFeature();
                }

                // Re-query solid body after rebuild
                object[] bodiesAfter = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
                IBody2 bodyAfter = (bodiesAfter != null && bodiesAfter.Length > 0) ? bodiesAfter[0] as IBody2 : body;
                faceCountAfter = bodyAfter != null ? bodyAfter.GetFaceCount() : faceCountBefore;

                errCode = -1;
                isWarn = false;
                if (newFeat != null)
                {
                    try { errCode = newFeat.GetErrorCode2(out isWarn); } catch { }
                }

                if (newFeat != null && errCode == 0 && faceCountAfter > faceCountBefore)
                {
                    createdSplitFeat = newFeat;
                    usedFlip = tryFlip;
                    break;
                }

                // Clean up unsuccessful split attempt while preserving sketch
                if (newFeat != null)
                {
                    try
                    {
                        doc.ClearSelection2(true);
                        if (newFeat.Select2(false, 0))
                        {
                            doc.Extension.DeleteSelection2(0);
                        }
                        doc.ClearSelection2(true);
                        doc.ForceRebuild3(false);
                        sketchFeat = FindFeatureByName(doc, sketchName.Trim());
                        if (sketchFeat == null)
                        {
                            break;
                        }
                    }
                    catch { }
                }
            }

            if (createdSplitFeat == null)
            {
                throw new InvalidOperationException(string.Format(
                    CultureInfo.InvariantCulture,
                    "Split Line Projection '{0}' basarisiz oldu (yuzey sayisi degismedi: {1} -> {2}, err={3}).",
                    sketchName, faceCountBefore, faceCountAfter, errCode));
            }

            if (!string.IsNullOrWhiteSpace(featureName))
            {
                try { createdSplitFeat.Name = featureName.Trim(); } catch { }
            }

            object[] sheetBodiesAfter = part.GetBodies2((int)swBodyType_e.swSheetBody, true) as object[];
            int surfaceCountAfter = sheetBodiesAfter != null ? sheetBodiesAfter.Length : 0;

            var newSplitFaces = new List<Dictionary<string, object>>();
            object[] finalBodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            if (finalBodies != null && finalBodies.Length > 0)
            {
                IBody2 bFinal = finalBodies[0] as IBody2;
                object[] facesFinal = bFinal != null ? bFinal.GetFaces() as object[] : null;
                if (facesFinal != null)
                {
                    for (int i = 0; i < facesFinal.Length; i++)
                    {
                        IFace2 f = facesFinal[i] as IFace2;
                        if (f == null) continue;
                        IFeature ff = null;
                        try { ff = f.GetFeature() as IFeature; } catch { }
                        if (ff != null && object.ReferenceEquals(ff, createdSplitFeat))
                        {
                            newSplitFaces.Add(BuildFaceInspectionDict(f, i, false));
                        }
                    }
                }
            }

            List<Dictionary<string, object>> rebuildErrors = CollectRebuildErrors(doc);
            bool healthy = errCode == 0 && rebuildErrors.Count == 0 && surfaceCountAfter == 0;

            return new Dictionary<string, object>
            {
                { "success", healthy },
                { "status", healthy ? "Basarili" : "Sorunlu" },
                { "feature_name", createdSplitFeat.Name },
                { "feature_type", createdSplitFeat.GetTypeName2() },
                { "sketch_used", sketchName.Trim() },
                { "single_direction", singleDirection },
                { "flip_direction_used", usedFlip },
                { "selected_target_faces", targetFaceDetails },
                { "face_count_before", faceCountBefore },
                { "face_count_after", faceCountAfter },
                { "added_faces_count", faceCountAfter - faceCountBefore },
                { "new_split_faces", newSplitFaces },
                { "solid_body_count", finalBodies != null ? finalBodies.Length : 0 },
                { "surface_body_count", surfaceCountAfter },
                { "rebuild_healthy", healthy },
                { "rebuild_errors", rebuildErrors },
                { "geometry_summary", GetSolidGeometrySummary(doc) }
            };
        }

        private static bool ContainsFaceRef(List<IFace2> list, IFace2 candidate)
        {
            foreach (IFace2 f in list)
            {
                if (object.ReferenceEquals(f, candidate)) return true;
            }
            return false;
        }

        // 7b11. Inspect exact cross-sections of Loft sketches and trimmed outer shell face
        public Dictionary<string, object> InspectShellProfile(
            int faceIndex = 0,
            double binSizeMm = 100.0,
            string bodyName = null,
            string axis = "x",
            double? bandMinMm = null,
            double? bandMaxMm = null,
            double crestOffsetMm = 25.0,
            string loftFeatureName = null)
        {
            Stopwatch sw = Stopwatch.StartNew();
            if (binSizeMm <= 0.0 || double.IsNaN(binSizeMm) || double.IsInfinity(binSizeMm))
            {
                binSizeMm = 100.0;
            }
            string axisNorm = string.IsNullOrWhiteSpace(axis) ? "x" : axis.Trim().ToLowerInvariant();
            int axisIdx = axisNorm == "y" ? 1 : (axisNorm == "z" ? 2 : 0);
            int lat1Idx = (axisIdx == 0) ? 1 : 0;
            int lat2Idx = (axisIdx == 2) ? 1 : 2;
            string[] axisNames = new string[] { "x", "y", "z" };
            string primaryAxisName = axisNames[axisIdx];
            string lat1AxisName = axisNames[lat1Idx];
            string lat2AxisName = axisNames[lat2Idx];
            bool hasBandFilter = bandMinMm.HasValue && bandMaxMm.HasValue && bandMaxMm.Value >= bandMinMm.Value;
            double effCrestOffset = crestOffsetMm >= 0.0 ? crestOffsetMm : 25.0;

            ISldWorks app;
            IModelDoc2 doc = GetActiveDocChecked(out app, (int)swDocumentTypes_e.swDocPART);
            IPartDoc part = (IPartDoc)doc;
            IBody2 body = FindSolidBodyByScope(part, string.IsNullOrWhiteSpace(bodyName) ? "largest" : bodyName);
            if (body == null) throw new InvalidOperationException("Hedef kati govde bulunamadi.");
            object[] rawFaces = body.GetFaces() as object[];
            if (rawFaces == null || faceIndex < 0 || faceIndex >= rawFaces.Length)
            {
                throw new ArgumentException("Gecersiz face_index: " + faceIndex);
            }

            Logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "InspectShellProfile called: body={0}, faceIndex={1}, axis={2}, binSize={3}",
                body.Name ?? "", faceIndex, primaryAxisName, binSizeMm));
            CadHudOverlay.UpdateStatus(
                "DOĞRULANIYOR",
                "Yüzey kesit profili analiz ediliyor...",
                string.Format(CultureInfo.InvariantCulture, "Yüzey #{0} ({1} ekseni, {2:0.#} mm)", faceIndex, primaryAxisName.ToUpperInvariant(), binSizeMm),
                60);

            IFace2 face = rawFaces[faceIndex] as IFace2;
            float[] tris = face.GetTessTriangles(true) as float[];
            float[] norms = face.GetTessNorms() as float[];
            var bins = new SortedDictionary<int, Dictionary<string, object>>();

            if (tris != null)
            {
                int vertCount = tris.Length / 3;
                for (int i = 0; i < vertCount; i++)
                {
                    if ((i & 1023) == 0) ThrowIfCancelled();
                    double[] ptMm = new double[] { tris[i * 3] * 1000.0, tris[i * 3 + 1] * 1000.0, tris[i * 3 + 2] * 1000.0 };
                    double axVal = ptMm[axisIdx];
                    double l1 = ptMm[lat1Idx];
                    double l2 = ptMm[lat2Idx];
                    double nx = (norms != null && norms.Length > i * 3 + 2) ? norms[i * 3] : 0.0;
                    double ny = (norms != null && norms.Length > i * 3 + 2) ? norms[i * 3 + 1] : 0.0;
                    double nz = (norms != null && norms.Length > i * 3 + 2) ? norms[i * 3 + 2] : 0.0;

                    int binKey = (int)Math.Round(axVal / binSizeMm) * (int)Math.Round(binSizeMm);
                    if (!bins.ContainsKey(binKey))
                    {
                        var initBin = new Dictionary<string, object>
                        {
                            { "axis", primaryAxisName },
                            { "bin_center_mm", binKey },
                            { lat1AxisName + "_min_mm", Math.Round(l1, 2) },
                            { lat1AxisName + "_max_mm", Math.Round(l1, 2) },
                            { lat2AxisName + "_min_mm", Math.Round(l2, 2) },
                            { lat2AxisName + "_max_mm", Math.Round(l2, 2) },
                            { lat2AxisName + "_at_" + lat1AxisName + "max_mm", Math.Round(l2, 2) },
                            { lat2AxisName + "_at_" + lat1AxisName + "min_mm", Math.Round(l2, 2) },
                            { "crest_half_span_" + lat1AxisName + "_mm", 0.0 },
                            { "crest_normal", new double[] { Math.Round(nx, 3), Math.Round(ny, 3), Math.Round(nz, 3) } }
                        };
                        if (hasBandFilter)
                        {
                            initBin["band_" + lat1AxisName + "_min_mm"] = null;
                            initBin["band_" + lat1AxisName + "_max_mm"] = null;
                        }
                        bins[binKey] = initBin;
                    }
                    var b = bins[binKey];
                    string l2MinKey = lat2AxisName + "_min_mm";
                    string l2MaxKey = lat2AxisName + "_max_mm";
                    string l1MinKey = lat1AxisName + "_min_mm";
                    string l1MaxKey = lat1AxisName + "_max_mm";

                    if (l2 < Convert.ToDouble(b[l2MinKey], CultureInfo.InvariantCulture)) b[l2MinKey] = Math.Round(l2, 2);
                    if (l2 > Convert.ToDouble(b[l2MaxKey], CultureInfo.InvariantCulture))
                    {
                        b[l2MaxKey] = Math.Round(l2, 2);
                        b["crest_normal"] = new double[] { Math.Round(nx, 3), Math.Round(ny, 3), Math.Round(nz, 3) };
                    }
                    if (l1 > Convert.ToDouble(b[l1MaxKey], CultureInfo.InvariantCulture))
                    {
                        b[l1MaxKey] = Math.Round(l1, 2);
                        b[lat2AxisName + "_at_" + lat1AxisName + "max_mm"] = Math.Round(l2, 2);
                    }
                    if (l1 < Convert.ToDouble(b[l1MinKey], CultureInfo.InvariantCulture))
                    {
                        b[l1MinKey] = Math.Round(l1, 2);
                        b[lat2AxisName + "_at_" + lat1AxisName + "min_mm"] = Math.Round(l2, 2);
                    }
                    if (hasBandFilter && l2 >= bandMinMm.Value && l2 <= bandMaxMm.Value)
                    {
                        string bMinKey = "band_" + lat1AxisName + "_min_mm";
                        string bMaxKey = "band_" + lat1AxisName + "_max_mm";
                        if (b[bMaxKey] == null || l1 > Convert.ToDouble(b[bMaxKey], CultureInfo.InvariantCulture)) b[bMaxKey] = Math.Round(l1, 2);
                        if (b[bMinKey] == null || l1 < Convert.ToDouble(b[bMinKey], CultureInfo.InvariantCulture)) b[bMinKey] = Math.Round(l1, 2);
                    }
                }

                string crestKey = "crest_half_span_" + lat1AxisName + "_mm";
                string maxKey = lat2AxisName + "_max_mm";
                for (int i = 0; i < vertCount; i++)
                {
                    if ((i & 1023) == 0) ThrowIfCancelled();
                    double[] ptMm = new double[] { tris[i * 3] * 1000.0, tris[i * 3 + 1] * 1000.0, tris[i * 3 + 2] * 1000.0 };
                    int binKey = (int)Math.Round(ptMm[axisIdx] / binSizeMm) * (int)Math.Round(binSizeMm);
                    var b = bins[binKey];
                    double crestMax = Convert.ToDouble(b[maxKey], CultureInfo.InvariantCulture);
                    if (ptMm[lat2Idx] >= crestMax - effCrestOffset && Math.Abs(ptMm[lat1Idx]) > Convert.ToDouble(b[crestKey], CultureInfo.InvariantCulture))
                    {
                        b[crestKey] = Math.Round(Math.Abs(ptMm[lat1Idx]), 2);
                    }
                }
            }

            var loftSections = new List<Dictionary<string, object>>();
            if (!string.IsNullOrWhiteSpace(loftFeatureName))
            {
                IMathUtility mathUtil = app.GetMathUtility() as IMathUtility;
                IFeature loftFeat = FindFeatureByName(doc, loftFeatureName.Trim());
                if (loftFeat != null && mathUtil != null)
                {
                    IFeature sub = loftFeat.GetFirstSubFeature() as IFeature;
                    while (sub != null)
                    {
                        ThrowIfCancelled();
                        ISketch sk = sub.GetSpecificFeature2() as ISketch;
                        if (sk != null)
                        {
                            var ptsWorld = new List<double[]>();
                            IMathTransform inv = sk.ModelToSketchTransform != null ? sk.ModelToSketchTransform.Inverse() as IMathTransform : null;
                            object[] skPts = sk.GetSketchPoints2() as object[];
                            if (skPts != null && inv != null)
                            {
                                foreach (object spObj in skPts)
                                {
                                    ISketchPoint sp = spObj as ISketchPoint;
                                    if (sp == null) continue;
                                    double[] wm = TransformPoint(mathUtil, inv, new double[] { sp.X, sp.Y, sp.Z });
                                    ptsWorld.Add(new double[] { MetersToMm(wm[0]), MetersToMm(wm[1]), MetersToMm(wm[2]) });
                                }
                            }
                            loftSections.Add(new Dictionary<string, object>
                            {
                                { "sketch_name", sub.Name },
                                { "point_count", ptsWorld.Count },
                                { "points_mm", ptsWorld }
                            });
                        }
                        sub = sub.GetNextSubFeature() as IFeature;
                    }
                }
            }

            var binList = new List<Dictionary<string, object>>(bins.Values);
            Logger.Info("InspectShellProfile finished in " + sw.ElapsedMilliseconds + " ms (bins=" + binList.Count + ").");
            var res = new Dictionary<string, object>
            {
                { "success", true },
                { "body_name", body.Name },
                { "face_index", faceIndex },
                { "axis", primaryAxisName },
                { "bin_size_mm", binSizeMm },
                { "bins", binList },
                { "elapsed_ms", sw.ElapsedMilliseconds }
            };
            if (!string.IsNullOrWhiteSpace(loftFeatureName))
            {
                res["loft_feature_name"] = loftFeatureName.Trim();
                res["loft_sections"] = loftSections;
            }
            return res;
        }

        // 7b12. Helper to find sketch/feature recursively including sub-features
        private static IFeature FindFeatureRecursive(IModelDoc2 doc, string featureName)
        {
            if (doc == null || string.IsNullOrWhiteSpace(featureName)) return null;
            string req = featureName.Trim();
            IFeature top = FindFeatureByName(doc, req);
            if (top != null) return top;
            IFeature f = (IFeature)doc.FirstFeature();
            while (f != null)
            {
                IFeature sub = f.GetFirstSubFeature() as IFeature;
                while (sub != null)
                {
                    if (string.Equals(sub.Name, req, StringComparison.OrdinalIgnoreCase))
                    {
                        return sub;
                    }
                    sub = sub.GetNextSubFeature() as IFeature;
                }
                f = (IFeature)f.GetNextFeature();
            }
            return null;
        }

        // 7b13. Inspect exact segments of an existing sketch in 3D world model coordinates (mm)
        public Dictionary<string, object> InspectSketch(string sketchName)
        {
            if (string.IsNullOrWhiteSpace(sketchName))
            {
                throw new ArgumentException("sketch_name belirtilmelidir.");
            }
            ISldWorks app = GetConnectedApp(false, true);
            IModelDoc2 doc = (IModelDoc2)app.ActiveDoc;
            if (doc == null) throw new InvalidOperationException("Aktif SolidWorks belgesi yok.");

            IFeature skFeat = FindFeatureRecursive(doc, sketchName.Trim());
            if (skFeat == null) throw new InvalidOperationException("Eskiz bulunamadi: " + sketchName);
            ISketch sk = skFeat.GetSpecificFeature2() as ISketch;
            if (sk == null) throw new InvalidOperationException("Belirtilen unsur bir eskiz degil: " + sketchName);

            IMathUtility mathUtil = app.GetMathUtility() as IMathUtility;
            IMathTransform skToModel = sk.ModelToSketchTransform != null ? sk.ModelToSketchTransform.Inverse() as IMathTransform : null;

            double[] planeOrigMm = new double[] { 0.0, 0.0, 0.0 };
            double[] planeNormal = new double[] { 0.0, 0.0, 1.0 };
            if (skToModel != null && mathUtil != null)
            {
                double[] om = TransformPoint(mathUtil, skToModel, new double[] { 0.0, 0.0, 0.0 });
                planeOrigMm = new double[] { MetersToMm(om[0]), MetersToMm(om[1]), MetersToMm(om[2]) };
                planeNormal = TransformUnitVector(mathUtil, skToModel, new double[] { 0.0, 0.0, 1.0 });
            }

            var segList = new List<Dictionary<string, object>>();
            object[] rawSegs = sk.GetSketchSegments() as object[];
            if (rawSegs != null)
            {
                for (int i = 0; i < rawSegs.Length; i++)
                {
                    ISketchSegment seg = rawSegs[i] as ISketchSegment;
                    if (seg == null) continue;
                    int segType = seg.GetType();
                    var d = new Dictionary<string, object>
                    {
                        { "index", i },
                        { "type_id", segType },
                        { "construction", seg.ConstructionGeometry }
                    };
                    if (segType == (int)swSketchSegments_e.swSketchLINE)
                    {
                        d["type"] = "Line";
                        ISketchLine ln = seg as ISketchLine;
                        if (ln != null)
                        {
                            ISketchPoint p1 = ln.GetStartPoint2() as ISketchPoint;
                            ISketchPoint p2 = ln.GetEndPoint2() as ISketchPoint;
                            if (p1 != null && p2 != null && skToModel != null && mathUtil != null)
                            {
                                double[] w1 = TransformPoint(mathUtil, skToModel, new double[] { p1.X, p1.Y, p1.Z });
                                double[] w2 = TransformPoint(mathUtil, skToModel, new double[] { p2.X, p2.Y, p2.Z });
                                d["start_mm"] = new double[] { Math.Round(MetersToMm(w1[0]), 4), Math.Round(MetersToMm(w1[1]), 4), Math.Round(MetersToMm(w1[2]), 4) };
                                d["end_mm"] = new double[] { Math.Round(MetersToMm(w2[0]), 4), Math.Round(MetersToMm(w2[1]), 4), Math.Round(MetersToMm(w2[2]), 4) };
                            }
                        }
                    }
                    else if (segType == (int)swSketchSegments_e.swSketchARC)
                    {
                        d["type"] = "Arc";
                        ISketchArc arc = seg as ISketchArc;
                        if (arc != null)
                        {
                            ISketchPoint p1 = arc.GetStartPoint2() as ISketchPoint;
                            ISketchPoint p2 = arc.GetEndPoint2() as ISketchPoint;
                            ISketchPoint pc = arc.GetCenterPoint2() as ISketchPoint;
                            d["radius_mm"] = Math.Round(MetersToMm(arc.GetRadius()), 4);
                            if (skToModel != null && mathUtil != null)
                            {
                                if (p1 != null)
                                {
                                    double[] w1 = TransformPoint(mathUtil, skToModel, new double[] { p1.X, p1.Y, p1.Z });
                                    d["start_mm"] = new double[] { Math.Round(MetersToMm(w1[0]), 4), Math.Round(MetersToMm(w1[1]), 4), Math.Round(MetersToMm(w1[2]), 4) };
                                }
                                if (p2 != null)
                                {
                                    double[] w2 = TransformPoint(mathUtil, skToModel, new double[] { p2.X, p2.Y, p2.Z });
                                    d["end_mm"] = new double[] { Math.Round(MetersToMm(w2[0]), 4), Math.Round(MetersToMm(w2[1]), 4), Math.Round(MetersToMm(w2[2]), 4) };
                                }
                                if (pc != null)
                                {
                                    double[] wc = TransformPoint(mathUtil, skToModel, new double[] { pc.X, pc.Y, pc.Z });
                                    d["center_mm"] = new double[] { Math.Round(MetersToMm(wc[0]), 4), Math.Round(MetersToMm(wc[1]), 4), Math.Round(MetersToMm(wc[2]), 4) };
                                }
                            }
                        }
                    }
                    else
                    {
                        d["type"] = "Other_" + segType;
                    }
                    segList.Add(d);
                }
            }

            return new Dictionary<string, object>
            {
                { "success", true },
                { "sketch_name", skFeat.Name },
                { "plane_origin_mm", planeOrigMm },
                { "plane_normal", planeNormal },
                { "segment_count", segList.Count },
                { "segments", segList }
            };
        }

        // 7b14. Replace geometry of an existing sketch using 3D world polygon coordinates ([x,y,z,r])
        public Dictionary<string, object> ReplaceSketchPolygon(string sketchName, List<double[]> points3DMm, bool closed = true)
        {
            if (string.IsNullOrWhiteSpace(sketchName)) throw new ArgumentException("sketch_name belirtilmelidir.");
            if (points3DMm == null || points3DMm.Count < (closed ? 3 : 2))
            {
                throw new ArgumentException("En az 3 kapali kose noktasi (points) belirtilmelidir.");
            }
            ISldWorks app = GetConnectedApp(false, true);
            IModelDoc2 doc = (IModelDoc2)app.ActiveDoc;
            if (doc == null || doc.GetType() != (int)swDocumentTypes_e.swDocPART)
            {
                throw new InvalidOperationException("Aktif bir Parca (Part) belgesi yok.");
            }
            if (doc.SketchManager.ActiveSketch != null)
            {
                doc.SketchManager.InsertSketch(true);
            }

            IFeature skFeat = FindFeatureRecursive(doc, sketchName.Trim());
            if (skFeat == null) throw new InvalidOperationException("Eskiz bulunamadi: " + sketchName);

            bool prevInputDimVal = false;
            try
            {
                prevInputDimVal = app.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate);
                app.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, false);
            }
            catch { }

            int lineCount = 0;
            int arcCount = 0;
            try
            {
                doc.ClearSelection2(true);
                if (!skFeat.Select2(false, 0))
                {
                    throw new InvalidOperationException("Eskiz secilemedi: " + skFeat.Name);
                }
                doc.EditSketch();
                ISketch activeSk = doc.SketchManager.ActiveSketch as ISketch;
                if (activeSk == null)
                {
                    throw new InvalidOperationException("Eskiz duzenleme moduna girilemedi: " + skFeat.Name);
                }

                // Delete all existing segments in the sketch
                doc.ClearSelection2(true);
                object[] oldSegs = activeSk.GetSketchSegments() as object[];
                if (oldSegs != null && oldSegs.Length > 0)
                {
                    for (int i = 0; i < oldSegs.Length; i++)
                    {
                        ISketchSegment seg = oldSegs[i] as ISketchSegment;
                        if (seg != null) seg.SelectByMark(i > 0, 0);
                    }
                    doc.EditDelete();
                }
                doc.ClearSelection2(true);

                SetSketchDatabaseMode(doc, true);
                var cleanPts = new List<double[]>(points3DMm);
                if (closed && cleanPts.Count >= 2)
                {
                    double[] f = cleanPts[0];
                    double[] l = cleanPts[cleanPts.Count - 1];
                    double d = Math.Sqrt(Math.Pow(l[0] - f[0], 2) + Math.Pow(l[1] - f[1], 2) + Math.Pow(l[2] - f[2], 2));
                    if (d < 1e-4) cleanPts.RemoveAt(cleanPts.Count - 1);
                }

                int n = cleanPts.Count;
                double[][] skPtsM = new double[n][];
                double[] radiiM = new double[n];
                for (int i = 0; i < n; i++)
                {
                    double[] p = cleanPts[i];
                    double[] worldM = new double[] { MmToMeters(p[0]), MmToMeters(p[1]), MmToMeters(p[2]) };
                    skPtsM[i] = ModelToSketchPoint(app, activeSk, worldM);
                    radiiM[i] = (p.Length >= 4 && p[3] > 0.0) ? MmToMeters(p[3]) : 0.0;
                }

                DrawAnalyticalSketchContour2D(doc, skPtsM, radiiM, closed, 0.00005, 0.0001, out lineCount, out arcCount);
                SetSketchDatabaseMode(doc, false);
                doc.SketchManager.InsertSketch(true);
            }
            finally
            {
                try { SetSketchDatabaseMode(doc, false); } catch { }
                try { if (doc.SketchManager.ActiveSketch != null) doc.SketchManager.InsertSketch(true); } catch { }
                try { app.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, prevInputDimVal); } catch { }
            }

            doc.ForceRebuild3(false);
            doc.ViewZoomtofit2();
            List<Dictionary<string, object>> rebuildErrors = CollectRebuildErrors(doc);
            bool healthy = rebuildErrors.Count == 0;

            return new Dictionary<string, object>
            {
                { "success", healthy },
                { "status", healthy ? "Basarili" : "Sorunlu" },
                { "sketch_name", skFeat.Name },
                { "line_segment_count", lineCount },
                { "arc_segment_count", arcCount },
                { "rebuild_healthy", healthy },
                { "rebuild_errors", rebuildErrors },
                { "geometry_summary", GetSolidGeometrySummary(doc) }
            };
        }

        // Helper: compute Parasolid solid-solid boolean intersection volume (mm^3) using non-destructive body copies
        private static double ComputeBodyOverlapVolumeMm3(IBody2 bodyA, IBody2 bodyB, out int opErr)
        {
            opErr = 0;
            if (bodyA == null || bodyB == null) return 0.0;
            try
            {
                IBody2 copyA = bodyA.Copy() as IBody2;
                IBody2 copyB = bodyB.Copy() as IBody2;
                if (copyA == null || copyB == null) return 0.0;
                object resObj = copyA.Operations2((int)swBodyOperationType_e.SWBODYINTERSECT, copyB, out opErr);
                object[] resBodies = resObj as object[];
                if (resBodies == null || resBodies.Length == 0) return 0.0;
                double totalVolMm3 = 0.0;
                foreach (object rb in resBodies)
                {
                    IBody2 b = rb as IBody2;
                    if (b == null) continue;
                    try
                    {
                        double[] mp = b.GetMassProperties(0.0) as double[];
                        if (mp != null && mp.Length >= 4 && mp[3] > 0.0)
                        {
                            totalVolMm3 += mp[3] * 1e9;
                        }
                    }
                    catch { }
                }
                return Math.Round(totalVolMm3, 4);
            }
            catch
            {
                opErr = -1;
                return 0.0;
            }
        }

        private static double MinDistancePointToBodyMm(IBody2 body, double[] ptMm)
        {
            if (body == null || ptMm == null || ptMm.Length < 3) return double.MaxValue;
            double tx = MmToMeters(ptMm[0]);
            double ty = MmToMeters(ptMm[1]);
            double tz = MmToMeters(ptMm[2]);
            double bestM = double.MaxValue;
            object[] faces = body.GetFaces() as object[];
            if (faces == null) return double.MaxValue;
            foreach (object fObj in faces)
            {
                IFace2 f = fObj as IFace2;
                if (f == null) continue;
                try
                {
                    double[] cp = f.GetClosestPointOn(tx, ty, tz) as double[];
                    if (cp != null && cp.Length >= 3)
                    {
                        double d = Math.Sqrt(Math.Pow(cp[0] - tx, 2) + Math.Pow(cp[1] - ty, 2) + Math.Pow(cp[2] - tz, 2));
                        if (d < bestM) bestM = d;
                    }
                }
                catch { }
            }
            return MetersToMm(bestM);
        }

        private static int CountBodyCheck3Faults(IBody2 body, out int invalidFaces, out int invalidEdges, out int openEdges)
        {
            invalidFaces = 0;
            invalidEdges = 0;
            openEdges = 0;
            if (body == null) return 0;
            int faults = 0;
            try
            {
                IFaultEntity fe = body.Check3 as IFaultEntity;
                if (fe != null)
                {
                    faults = fe.Count;
                    for (int k = 0; k < faults; k++)
                    {
                        object ent = fe.get_Entity2(k);
                        if (ent is IFace2) invalidFaces++;
                        else if (ent is IEdge) invalidEdges++;
                    }
                }
            }
            catch { }
            try
            {
                object[] edges = body.GetEdges() as object[];
                if (edges != null)
                {
                    foreach (object eObj in edges)
                    {
                        IEdge e = eObj as IEdge;
                        if (e == null) continue;
                        object[] adj = e.GetTwoAdjacentFaces2() as object[];
                        int cnt = 0;
                        if (adj != null)
                        {
                            foreach (object a in adj) if (a != null) cnt++;
                        }
                        if (cnt < 2) openEdges++;
                    }
                }
            }
            catch { }
            return faults;
        }

        // 7b15. Create conformal 3D solid body from a curved/planar Split Line face via 0 mm Offset Surface -> Outward Thicken (Merge=OFF)
        public Dictionary<string, object> ThickenFaceToSolidBody(
            int? faceIndex,
            double[] facePointMm,
            string featureNameFilter,
            double thicknessMm,
            string bodyName,
            string offsetFeatureName,
            int sourceBodyIndex = 0,
            double maxFaceDistMm = 20.0)
        {
            if (thicknessMm <= 0.0) throw new ArgumentException("thickness_mm pozitif olmalidir.");
            if (!faceIndex.HasValue && (facePointMm == null || facePointMm.Length < 3) && string.IsNullOrWhiteSpace(featureNameFilter))
            {
                throw new ArgumentException("face_index, face_point_mm veya feature_name_filter belirtilmelidir.");
            }

            Stopwatch sw = Stopwatch.StartNew();
            ISldWorks app;
            IModelDoc2 doc = GetActiveDocChecked(out app, (int)swDocumentTypes_e.swDocPART);
            if (doc.SketchManager.ActiveSketch != null)
            {
                doc.SketchManager.InsertSketch(true);
            }
            Logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "ThickenFaceToSolidBody called: bodyName={0}, thickMm={1}, featFilter={2}",
                bodyName ?? "", thicknessMm, featureNameFilter ?? ""));
            CadHudOverlay.UpdateStatus(
                "ÇİZİYOR",
                "Yüzey kalınlaştırma (Offset + Thicken) uygulanıyor...",
                string.Format(CultureInfo.InvariantCulture, "{0:0.##} mm ({1})", thicknessMm, string.IsNullOrWhiteSpace(bodyName) ? "Yeni Gövde" : bodyName),
                75);

            IPartDoc part = (IPartDoc)doc;
            object[] solidBodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            if (solidBodies == null || solidBodies.Length <= sourceBodyIndex)
            {
                throw new InvalidOperationException("Kaynak kati govde bulunamadi (source_body_index=" + sourceBodyIndex + ").");
            }
            IBody2 cabinBody = solidBodies[sourceBodyIndex] as IBody2;
            object[] rawFaces = cabinBody.GetFaces() as object[];
            if (rawFaces == null || rawFaces.Length == 0) throw new InvalidOperationException("Kaynak govdede yuzey yok.");

            IFace2 targetFace = null;
            int resolvedFaceIdx = -1;
            if (faceIndex.HasValue)
            {
                if (faceIndex.Value < 0 || faceIndex.Value >= rawFaces.Length)
                    throw new ArgumentException("Gecersiz face_index: " + faceIndex.Value);
                targetFace = rawFaces[faceIndex.Value] as IFace2;
                resolvedFaceIdx = faceIndex.Value;
            }
            else
            {
                double bestDistM = double.MaxValue;
                bool hasPt = facePointMm != null && facePointMm.Length >= 3;
                double tx = hasPt ? MmToMeters(facePointMm[0]) : 0.0;
                double ty = hasPt ? MmToMeters(facePointMm[1]) : 0.0;
                double tz = hasPt ? MmToMeters(facePointMm[2]) : 0.0;

                for (int i = 0; i < rawFaces.Length; i++)
                {
                    IFace2 f = rawFaces[i] as IFace2;
                    if (f == null) continue;
                    if (!string.IsNullOrWhiteSpace(featureNameFilter))
                    {
                        string fn = "";
                        try { IFeature ff = f.GetFeature() as IFeature; if (ff != null) fn = ff.Name ?? ""; } catch { }
                        if (fn.IndexOf(featureNameFilter.Trim(), StringComparison.OrdinalIgnoreCase) < 0) continue;
                    }
                    if (!hasPt)
                    {
                        targetFace = f;
                        resolvedFaceIdx = i;
                        break;
                    }
                    try
                    {
                        double[] cp = f.GetClosestPointOn(tx, ty, tz) as double[];
                        if (cp != null && cp.Length >= 3)
                        {
                            double d = Math.Sqrt(Math.Pow(cp[0] - tx, 2) + Math.Pow(cp[1] - ty, 2) + Math.Pow(cp[2] - tz, 2));
                            if (d < bestDistM)
                            {
                                bestDistM = d;
                                targetFace = f;
                                resolvedFaceIdx = i;
                            }
                        }
                    }
                    catch { }
                }
                if (hasPt && MetersToMm(bestDistM) > maxFaceDistMm)
                {
                    throw new InvalidOperationException(string.Format(
                        CultureInfo.InvariantCulture,
                        "Hedef yuzey bulunamadi (en yakin mesafe={0:F2} mm > {1:F1} mm).",
                        MetersToMm(bestDistM), maxFaceDistMm));
                }
            }

            if (targetFace == null) throw new InvalidOperationException("Hedef yuzey secilemedi.");

            Dictionary<string, object> srcInfo = BuildFaceInspectionDict(targetFace, resolvedFaceIdx, false, true);
            double srcAreaMm2 = Convert.ToDouble(srcInfo["area_mm2"], CultureInfo.InvariantCulture);
            double[] srcCenterMm = srcInfo["center_mm"] as double[];
            double[] srcNormal = srcInfo["normal"] as double[];

            // Step 1: Create 0 mm Offset Surface from targetFace
            var beforeFeats = new HashSet<IFeature>();
            IFeature fw = (IFeature)doc.FirstFeature();
            while (fw != null) { beforeFeats.Add(fw); fw = (IFeature)fw.GetNextFeature(); }

            var beforeSheetNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            object[] sheetsBefore = part.GetBodies2((int)swBodyType_e.swSheetBody, true) as object[];
            if (sheetsBefore != null)
            {
                foreach (object sb in sheetsBefore) { IBody2 b = sb as IBody2; if (b != null && !string.IsNullOrEmpty(b.Name)) beforeSheetNames.Add(b.Name); }
            }

            IFeature offsetFeat = null;
            IFeature thickenFeat = null;
            IBody2 newGlassBody = null;
            int usedSide = 0;
            double finalOverlapMm3 = 0.0;
            double finalProbeOutMm = 0.0;
            double finalProbeInMm = 0.0;
            var attemptLogs = new List<string>();

            IFeatureManager fm;
            IModelView mv;
            FreezeViewportAndTree(doc, out fm, out mv);
            try
            {
                doc.ClearSelection2(true);
                ISelectionMgr selMgr = (ISelectionMgr)doc.SelectionManager;
                SelectData sd1 = selMgr.CreateSelectData();
                if (sd1 != null) sd1.Mark = 1;
                if (!((IEntity)targetFace).Select4(false, sd1))
                {
                    throw new InvalidOperationException("Hedef yuzey Mark=1 ile secilemedi.");
                }

                doc.InsertOffsetSurface(0.0, false);
                doc.ClearSelection2(true);
                doc.ForceRebuild3(false);

                IFeature fa = (IFeature)doc.FirstFeature();
                while (fa != null)
                {
                    if (!beforeFeats.Contains(fa)) offsetFeat = fa;
                    fa = (IFeature)fa.GetNextFeature();
                }
                if (offsetFeat == null) throw new InvalidOperationException("0 mm Offset Surface unsuru olusturulamadi.");

                if (!string.IsNullOrWhiteSpace(offsetFeatureName))
                {
                    try { offsetFeat.Name = offsetFeatureName.Trim(); } catch { }
                }

                object[] sheetsAfter = part.GetBodies2((int)swBodyType_e.swSheetBody, true) as object[];
                IBody2 newSheet = null;
                if (sheetsAfter != null)
                {
                    foreach (object sb in sheetsAfter)
                    {
                        IBody2 b = sb as IBody2;
                        if (b != null && !beforeSheetNames.Contains(b.Name ?? ""))
                        {
                            newSheet = b;
                        }
                    }
                    if (newSheet == null && sheetsAfter.Length > 0) newSheet = sheetsAfter[sheetsAfter.Length - 1] as IBody2;
                }
                if (newSheet == null)
                {
                    try { doc.ClearSelection2(true); if (offsetFeat.Select2(false, 0)) doc.Extension.DeleteSelection2(0); } catch { }
                    throw new InvalidOperationException("0 mm Offset Surface govdesi (SurfaceBody) olusturulamadi.");
                }

                // Step 2: Thicken outward by thicknessMm with Merge=false, auto-verifying outward direction & 0 overlap
                var beforeSolidNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                object[] solidsBeforeThicken = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
                if (solidsBeforeThicken != null)
                {
                    foreach (object sb in solidsBeforeThicken) { IBody2 b = sb as IBody2; if (b != null && !string.IsNullOrEmpty(b.Name)) beforeSolidNames.Add(b.Name); }
                }

                double[] probeOutMm = new double[]
                {
                    srcCenterMm[0] + srcNormal[0] * thicknessMm,
                    srcCenterMm[1] + srcNormal[1] * thicknessMm,
                    srcCenterMm[2] + srcNormal[2] * thicknessMm
                };
                double[] probeInMm = new double[]
                {
                    srcCenterMm[0] - srcNormal[0] * thicknessMm,
                    srcCenterMm[1] - srcNormal[1] * thicknessMm,
                    srcCenterMm[2] - srcNormal[2] * thicknessMm
                };

                int[] sideAttempts = new int[] { 0, 1 };
                foreach (int trySide in sideAttempts)
                {
                    ThrowIfCancelled();
                    object[] curSheets = part.GetBodies2((int)swBodyType_e.swSheetBody, true) as object[];
                    IBody2 curSheet = null;
                    if (curSheets != null)
                    {
                        foreach (object sb in curSheets)
                        {
                            IBody2 b = sb as IBody2;
                            if (b != null && !beforeSheetNames.Contains(b.Name ?? "")) curSheet = b;
                        }
                        if (curSheet == null && curSheets.Length > 0) curSheet = curSheets[curSheets.Length - 1] as IBody2;
                    }

                    doc.ClearSelection2(true);
                    bool selOk = false;
                    if (curSheet != null && !string.IsNullOrEmpty(curSheet.Name))
                    {
                        selOk = doc.Extension.SelectByID2(curSheet.Name, "SURFACEBODY", 0.0, 0.0, 0.0, false, 1, null, 0);
                    }
                    if (!selOk || selMgr.GetSelectedObjectCount2(1) == 0)
                    {
                        doc.ClearSelection2(true);
                        selOk = offsetFeat.Select2(false, 1);
                    }
                    if (!selOk) throw new InvalidOperationException("Offset yuzeyi Thicken icin secilemedi: " + offsetFeat.Name);

                    IFeature candFeat = doc.FeatureManager.FeatureBossThicken(
                        MmToMeters(thicknessMm),
                        trySide,
                        0,
                        false,
                        false,
                        false,
                        false) as IFeature;
                    doc.ClearSelection2(true);
                    doc.ForceRebuild3(false);

                    if (candFeat == null)
                    {
                        attemptLogs.Add("side=" + trySide + ": candFeat=null");
                        continue;
                    }

                    object[] solidsAfter = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
                    IBody2 candBody = null;
                    IBody2 curCabin = null;
                    int maxCabinFaces = -1;
                    if (solidsAfter != null)
                    {
                        foreach (object sb in solidsAfter)
                        {
                            IBody2 b = sb as IBody2;
                            if (b == null) continue;
                            if (string.Equals(b.Name, candFeat.Name, StringComparison.OrdinalIgnoreCase) || !beforeSolidNames.Contains(b.Name ?? ""))
                            {
                                candBody = b;
                            }
                        }
                        foreach (object sb in solidsAfter)
                        {
                            IBody2 b = sb as IBody2;
                            if (b == null || object.ReferenceEquals(b, candBody)) continue;
                            if (candBody != null && string.Equals(b.Name, candBody.Name, StringComparison.OrdinalIgnoreCase)) continue;
                            int fc = b.GetFaceCount();
                            if (fc > maxCabinFaces)
                            {
                                maxCabinFaces = fc;
                                curCabin = b;
                            }
                        }
                    }
                    if (curCabin == null) curCabin = cabinBody;

                    if (candBody == null)
                    {
                        attemptLogs.Add("side=" + trySide + ": candBody=null feat=" + candFeat.Name);
                        doc.ClearSelection2(true);
                        if (candFeat.Select2(false, 0)) doc.Extension.DeleteSelection2(0);
                        doc.ForceRebuild3(false);
                        continue;
                    }

                    double dOut = MinDistancePointToBodyMm(candBody, probeOutMm);
                    double dIn = MinDistancePointToBodyMm(candBody, probeInMm);
                    int opErr;
                    double overlapVol = ComputeBodyOverlapVolumeMm3(curCabin, candBody, out opErr);
                    attemptLogs.Add(string.Format(CultureInfo.InvariantCulture, "side={0}: feat={1} body={2} cabin={3} dOut={4:F3} dIn={5:F3} overlap={6:F2} err={7}",
                        trySide, candFeat.Name, candBody.Name, curCabin != null ? curCabin.Name : "null", dOut, dIn, overlapVol, opErr));

                    bool isOutward = (dOut < dIn) && (overlapVol <= 0.1);
                    if (isOutward || trySide == 1)
                    {
                        thickenFeat = candFeat;
                        newGlassBody = candBody;
                        cabinBody = curCabin;
                        usedSide = trySide;
                        finalOverlapMm3 = overlapVol;
                        finalProbeOutMm = Math.Round(dOut, 4);
                        finalProbeInMm = Math.Round(dIn, 4);
                        break;
                    }

                    doc.ClearSelection2(true);
                    if (candFeat.Select2(false, 0))
                    {
                        doc.Extension.DeleteSelection2(0);
                    }
                    doc.ClearSelection2(true);
                    doc.ForceRebuild3(false);
                }

                if (thickenFeat == null || newGlassBody == null)
                {
                    try
                    {
                        doc.ClearSelection2(true);
                        if (offsetFeat != null && offsetFeat.Select2(false, 0)) doc.Extension.DeleteSelection2(0);
                        doc.ForceRebuild3(false);
                    }
                    catch { }
                    throw new InvalidOperationException("FeatureBossThicken basarisiz oldu: " + (bodyName ?? offsetFeat.Name));
                }

                if (!string.IsNullOrWhiteSpace(bodyName))
                {
                    string bn = bodyName.Trim();
                    try { thickenFeat.Name = bn; } catch { }
                    try { newGlassBody.Name = bn; } catch { }
                    doc.ForceRebuild3(false);
                }
            }
            finally
            {
                RestoreViewportAndTree(fm, mv);
            }
            Logger.Info("ThickenFaceToSolidBody finished in " + sw.ElapsedMilliseconds + " ms: body=" + (newGlassBody != null ? newGlassBody.Name : ""));
            // Re-fetch bodies after rename
            object[] finalSolids = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            object[] finalSheets = part.GetBodies2((int)swBodyType_e.swSheetBody, true) as object[];
            int finalSolidCount = finalSolids != null ? finalSolids.Length : 0;
            int finalSheetCount = finalSheets != null ? finalSheets.Length : 0;

            IBody2 finalCabin = cabinBody;
            int maxFinalFaces = -1;
            if (finalSolids != null)
            {
                foreach (object sb in finalSolids)
                {
                    IBody2 b = sb as IBody2;
                    if (b == null) continue;
                    if (!string.IsNullOrWhiteSpace(bodyName) && string.Equals(b.Name, bodyName.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
                    int fc = b.GetFaceCount();
                    if (fc > maxFinalFaces) { maxFinalFaces = fc; finalCabin = b; }
                }
            }
            IBody2 finalGlass = newGlassBody;
            if (finalSolids != null && !string.IsNullOrWhiteSpace(bodyName))
            {
                foreach (object sb in finalSolids)
                {
                    IBody2 b = sb as IBody2;
                    if (b != null && string.Equals(b.Name, bodyName.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        finalGlass = b;
                        break;
                    }
                }
            }

            double glassVolMm3 = 0.0;
            double glassAreaMm2 = 0.0;
            try
            {
                double[] mp = finalGlass.GetMassProperties(0.0) as double[];
                if (mp != null && mp.Length >= 5)
                {
                    glassVolMm3 = Math.Round(mp[3] * 1e9, 2);
                    glassAreaMm2 = Math.Round(mp[4] * 1e6, 2);
                }
            }
            catch { }

            double minGapMm = -1.0;
            try
            {
                object pt1 = null, pt2 = null;
                double distM = doc.ClosestDistance(finalCabin, finalGlass, out pt1, out pt2);
                minGapMm = Math.Round(MetersToMm(distM), 5);
            }
            catch { }

            int invF, invE, openE;
            int check3Faults = CountBodyCheck3Faults(finalGlass, out invF, out invE, out openE);
            List<Dictionary<string, object>> rebuildErrors = CollectRebuildErrors(doc);
            bool healthy = check3Faults == 0 && openE == 0 && finalOverlapMm3 <= 0.01 && rebuildErrors.Count == 0 && finalSheetCount == 0;

            return new Dictionary<string, object>
            {
                { "success", healthy },
                { "status", healthy ? "Basarili" : "Sorunlu" },
                { "body_name", finalGlass.Name },
                { "feature_name", thickenFeat.Name },
                { "offset_feature_name", offsetFeat.Name },
                { "side_used", usedSide },
                { "thickness_mm", thicknessMm },
                { "source_face_index", resolvedFaceIdx },
                { "source_face_area_mm2", srcAreaMm2 },
                { "glass_volume_mm3", glassVolMm3 },
                { "glass_surface_area_mm2", glassAreaMm2 },
                { "effective_thickness_mm", srcAreaMm2 > 1.0 ? Math.Round(glassVolMm3 / srcAreaMm2, 4) : 0.0 },
                { "probe_dist_out_mm", finalProbeOutMm },
                { "probe_dist_in_mm", finalProbeInMm },
                { "overlap_with_cabin_mm3", finalOverlapMm3 },
                { "min_gap_to_cabin_mm", minGapMm },
                { "check3_fault_count", check3Faults },
                { "invalid_faces", invF },
                { "invalid_edges", invE },
                { "open_edges", openE },
                { "solid_body_count", finalSolidCount },
                { "surface_body_count", finalSheetCount },
                { "attempt_logs", attemptLogs },
                { "rebuild_healthy", rebuildErrors.Count == 0 },
                { "rebuild_errors", rebuildErrors }
            };
        }

        // 7b16. Multi-body Part Interference Detection + per-body Check3 + ClosestDistance contact verification
        public Dictionary<string, object> CheckPartBodyInterference(string mainBodyName = null)
        {
            Stopwatch sw = Stopwatch.StartNew();
            ISldWorks app;
            IModelDoc2 doc = GetActiveDocChecked(out app, (int)swDocumentTypes_e.swDocPART);
            if (doc.SketchManager.ActiveSketch != null)
            {
                doc.SketchManager.InsertSketch(true);
            }
            Logger.Info("CheckPartBodyInterference called (mainBodyName=" + (mainBodyName ?? "") + ").");
            CadHudOverlay.UpdateStatus(
                "DOĞRULANIYOR",
                "Gövde girişim ve temas testi çalıştırılıyor...",
                "Çok gövdeli Check3 + Parasolid hacim kontrolü",
                70);

            IPartDoc part = (IPartDoc)doc;
            object[] solidBodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            object[] sheetBodies = part.GetBodies2((int)swBodyType_e.swSheetBody, true) as object[];
            int solidCount = solidBodies != null ? solidBodies.Length : 0;
            int surfaceCount = sheetBodies != null ? sheetBodies.Length : 0;

            if (!string.IsNullOrWhiteSpace(mainBodyName) && solidCount > 0)
            {
                IBody2 b0 = solidBodies[0] as IBody2;
                if (b0 != null)
                {
                    try { b0.Name = mainBodyName.Trim(); } catch { }
                }
            }

            var bodiesList = new List<IBody2>();
            var bodyReports = new List<Dictionary<string, object>>();
            int totalCheck3Faults = 0;
            int totalInvalidFaces = 0;
            int totalInvalidEdges = 0;
            int totalOpenEdges = 0;

            for (int i = 0; i < solidCount; i++)
            {
                IBody2 b = solidBodies[i] as IBody2;
                if (b == null) continue;
                bodiesList.Add(b);
                int invF, invE, openE;
                int faults = CountBodyCheck3Faults(b, out invF, out invE, out openE);
                totalCheck3Faults += faults;
                totalInvalidFaces += invF;
                totalInvalidEdges += invE;
                totalOpenEdges += openE;

                double volMm3 = 0.0, areaMm2 = 0.0;
                try
                {
                    double[] mp = b.GetMassProperties(0.0) as double[];
                    if (mp != null && mp.Length >= 5)
                    {
                        volMm3 = Math.Round(mp[3] * 1e9, 2);
                        areaMm2 = Math.Round(mp[4] * 1e6, 2);
                    }
                }
                catch { }

                double[] bMin = null, bMax = null;
                try
                {
                    double[] box = b.GetBodyBox() as double[];
                    if (box != null && box.Length >= 6)
                    {
                        bMin = new double[] { Math.Round(MetersToMm(box[0]), 2), Math.Round(MetersToMm(box[1]), 2), Math.Round(MetersToMm(box[2]), 2) };
                        bMax = new double[] { Math.Round(MetersToMm(box[3]), 2), Math.Round(MetersToMm(box[4]), 2), Math.Round(MetersToMm(box[5]), 2) };
                    }
                }
                catch { }

                bodyReports.Add(new Dictionary<string, object>
                {
                    { "index", i },
                    { "name", b.Name },
                    { "face_count", b.GetFaceCount() },
                    { "edge_count", b.GetEdgeCount() },
                    { "volume_mm3", volMm3 },
                    { "surface_area_mm2", areaMm2 },
                    { "check3_fault_count", faults },
                    { "invalid_faces", invF },
                    { "invalid_edges", invE },
                    { "open_edges", openE },
                    { "bbox_min_mm", bMin },
                    { "bbox_max_mm", bMax }
                });
            }

            var pairReports = new List<Dictionary<string, object>>();
            int interferingPairs = 0;
            double totalOverlapMm3 = 0.0;

            for (int i = 0; i < bodiesList.Count; i++)
            {
                ThrowIfCancelled();
                for (int j = i + 1; j < bodiesList.Count; j++)
                {
                    ThrowIfCancelled();
                    IBody2 bA = bodiesList[i];
                    IBody2 bB = bodiesList[j];
                    int opErr;
                    double overlapMm3 = ComputeBodyOverlapVolumeMm3(bA, bB, out opErr);
                    double minDistMm = -1.0;
                    try
                    {
                        object ptA = null, ptB = null;
                        double dm = doc.ClosestDistance(bA, bB, out ptA, out ptB);
                        minDistMm = Math.Round(MetersToMm(dm), 5);
                    }
                    catch { }

                    bool isInterfering = overlapMm3 > 0.01;
                    if (isInterfering)
                    {
                        interferingPairs++;
                        totalOverlapMm3 += overlapMm3;
                    }

                    pairReports.Add(new Dictionary<string, object>
                    {
                        { "body_a", bA.Name },
                        { "body_b", bB.Name },
                        { "overlap_volume_mm3", overlapMm3 },
                        { "min_distance_mm", minDistMm },
                        { "is_conformal_touch", !isInterfering && minDistMm >= 0.0 && minDistMm <= 0.005 },
                        { "interfering", isInterfering },
                        { "boolean_op_code", opErr }
                    });
                }
            }

            bool passed = surfaceCount == 0 && totalCheck3Faults == 0 && totalInvalidFaces == 0 && totalInvalidEdges == 0 && totalOpenEdges == 0 && interferingPairs == 0;
            return new Dictionary<string, object>
            {
                { "success", true },
                { "passed", passed },
                { "solid_body_count", solidCount },
                { "surface_body_count", surfaceCount },
                { "total_check3_faults", totalCheck3Faults },
                { "total_invalid_faces", totalInvalidFaces },
                { "total_invalid_edges", totalInvalidEdges },
                { "total_open_edges", totalOpenEdges },
                { "interfering_pair_count", interferingPairs },
                { "total_overlap_volume_mm3", Math.Round(totalOverlapMm3, 4) },
                { "bodies", bodyReports },
                { "pairs", pairReports }
            };
        }

        private IBody2 FindSolidBodyByScope(IPartDoc part, string scopeSpec)
        {
            object[] rawBodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            if (rawBodies == null || rawBodies.Length == 0) return null;

            bool pickLargest = string.IsNullOrWhiteSpace(scopeSpec)
                || string.Equals(scopeSpec.Trim(), "largest", StringComparison.OrdinalIgnoreCase);

            if (!pickLargest)
            {
                string want = scopeSpec.Trim();
                foreach (object o in rawBodies)
                {
                    IBody2 b = o as IBody2;
                    if (b != null && string.Equals(b.Name, want, StringComparison.OrdinalIgnoreCase))
                    {
                        return b;
                    }
                }
            }

            IBody2 largest = null;
            double bestVol = -1.0;
            foreach (object o in rawBodies)
            {
                IBody2 b = o as IBody2;
                if (b == null) continue;
                double v = GetBodyVolumeMm3(b);
                if (v > bestVol)
                {
                    bestVol = v;
                    largest = b;
                }
            }
            return largest;
        }

        private static double GetBodyVolumeMm3(IBody2 body)
        {
            if (body == null) return 0.0;
            try
            {
                double[] mp = body.GetMassProperties(0.0) as double[];
                if (mp != null && mp.Length >= 4)
                {
                    return mp[3] * 1e9;
                }
            }
            catch { }
            return 0.0;
        }

        private static void EnsureExtrudeBodyScope(IModelDoc2 doc, IFeature extrudeFeat, IBody2 targetBody)
        {
            if (doc == null || extrudeFeat == null || targetBody == null) return;
            try
            {
                IExtrudeFeatureData2 data = extrudeFeat.GetDefinition() as IExtrudeFeatureData2;
                if (data == null) return;
                if (data.AccessSelections(doc, null))
                {
                    bool needMod = false;
                    if (!data.Merge) { data.Merge = true; needMod = true; }
                    if (!data.FeatureScope) { data.FeatureScope = true; needMod = true; }
                    if (data.AutoSelect) { data.AutoSelect = false; needMod = true; }

                    bool targetAlreadyMatches = false;
                    object[] scoped = data.FeatureScopeBodies as object[];
                    if (scoped != null && scoped.Length == 1)
                    {
                        IBody2 scopedBody = scoped[0] as IBody2;
                        if (scopedBody != null &&
                            (object.ReferenceEquals(scopedBody, targetBody) ||
                             string.Equals(scopedBody.Name ?? "", targetBody.Name ?? "", StringComparison.OrdinalIgnoreCase)))
                        {
                            targetAlreadyMatches = true;
                        }
                    }

                    if (!targetAlreadyMatches)
                    {
                        data.FeatureScopeBodies = new object[] { targetBody };
                        needMod = true;
                    }
                    if (needMod)
                    {
                        extrudeFeat.ModifyDefinition(data, doc, null);
                    }
                    else
                    {
                        data.ReleaseSelectionAccess();
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("EnsureExtrudeBodyScope warning: " + ex.Message);
            }
        }

        // 7b16b. Sketch on a planar SplitLine face -> Convert Entities -> Boss-Extrude (Merge ONLY with main body) + Delta V > 0 auto-direction verification
        public Dictionary<string, object> ExtrudeFaceConvertEntities(
            string featureNameFilter,
            double[] facePointMm,
            double maxFaceAreaMm2,
            double depthMm,
            string targetBodyScope,
            string sketchName,
            string featureName,
            bool ensurePositiveVolumeDelta = true)
        {
            if (depthMm <= 0.0) throw new ArgumentException("depth_mm pozitif olmalidir.");
            if (string.IsNullOrWhiteSpace(featureNameFilter) && (facePointMm == null || facePointMm.Length < 3))
            {
                throw new ArgumentException("feature_name_filter veya face_point_mm belirtilmelidir.");
            }

            Stopwatch sw = Stopwatch.StartNew();
            ISldWorks app;
            IModelDoc2 doc = GetActiveDocChecked(out app, (int)swDocumentTypes_e.swDocPART);
            if (doc.SketchManager.ActiveSketch != null)
            {
                doc.SketchManager.InsertSketch(true);
            }
            Logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "ExtrudeFaceConvertEntities called: filter={0}, depthMm={1}, scope={2}",
                featureNameFilter ?? "", depthMm, targetBodyScope ?? ""));
            CadHudOverlay.UpdateStatus(
                "ÇİZİYOR",
                "Yüzey konturu Convert Entities ile ekstrüze ediliyor...",
                string.Format(CultureInfo.InvariantCulture, "{0} ({1:0.#} mm)", string.IsNullOrWhiteSpace(featureName) ? (featureNameFilter ?? "Extrude") : featureName, depthMm),
                75);

            IPartDoc part = (IPartDoc)doc;
            IBody2 mainBody = FindSolidBodyByScope(part, targetBodyScope);
            if (mainBody == null)
            {
                throw new InvalidOperationException("Ana kati govde bulunamadi.");
            }

            string mainBodyNameBefore = mainBody.Name;
            double mainVolBeforeMm3 = GetBodyVolumeMm3(mainBody);

            var otherBodiesBefore = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            object[] allBodiesBefore = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            int solidCountBefore = allBodiesBefore != null ? allBodiesBefore.Length : 0;
            if (allBodiesBefore != null)
            {
                foreach (object o in allBodiesBefore)
                {
                    IBody2 b = o as IBody2;
                    if (b == null || string.Equals(b.Name, mainBodyNameBefore, StringComparison.OrdinalIgnoreCase)) continue;
                    otherBodiesBefore[b.Name] = GetBodyVolumeMm3(b);
                }
            }

            object[] rawFaces = mainBody.GetFaces() as object[];
            if (rawFaces == null || rawFaces.Length == 0)
            {
                throw new InvalidOperationException("Ana govdede yuzey bulunamadi.");
            }

            bool hasPt = facePointMm != null && facePointMm.Length >= 3;
            double tx = hasPt ? MmToMeters(facePointMm[0]) : 0.0;
            double ty = hasPt ? MmToMeters(facePointMm[1]) : 0.0;
            double tz = hasPt ? MmToMeters(facePointMm[2]) : 0.0;

            IFace2 targetFace = null;
            int resolvedFaceIdx = -1;
            double bestScore = double.MaxValue;

            for (int i = 0; i < rawFaces.Length; i++)
            {
                IFace2 f = rawFaces[i] as IFace2;
                if (f == null) continue;
                ISurface surf = f.GetSurface() as ISurface;
                if (surf == null || !surf.IsPlane()) continue;

                if (!string.IsNullOrWhiteSpace(featureNameFilter))
                {
                    string fn = "";
                    try { IFeature ff = f.GetFeature() as IFeature; if (ff != null) fn = ff.Name ?? ""; } catch { }
                    if (fn.IndexOf(featureNameFilter.Trim(), StringComparison.OrdinalIgnoreCase) < 0) continue;
                }

                double areaMm2 = f.GetArea() * 1e6;
                if (maxFaceAreaMm2 > 0.0 && areaMm2 > maxFaceAreaMm2) continue;

                double score = areaMm2;
                if (hasPt)
                {
                    try
                    {
                        double[] cp = f.GetClosestPointOn(tx, ty, tz) as double[];
                        if (cp != null && cp.Length >= 3)
                        {
                            double distMm = MetersToMm(Math.Sqrt(
                                Math.Pow(cp[0] - tx, 2) + Math.Pow(cp[1] - ty, 2) + Math.Pow(cp[2] - tz, 2)));
                            score = distMm;
                        }
                        else continue;
                    }
                    catch { continue; }
                }

                if (score < bestScore)
                {
                    bestScore = score;
                    targetFace = f;
                    resolvedFaceIdx = i;
                }
            }

            if (targetFace == null || (hasPt && bestScore > 25.0))
            {
                throw new InvalidOperationException(string.Format(
                    CultureInfo.InvariantCulture,
                    "Hedef duzlemsel SplitLine yuzeyi bulunamadi (filter='{0}', bestScore={1:F2}).",
                    featureNameFilter ?? "", bestScore));
            }

            Dictionary<string, object> faceInfo = BuildFaceInspectionDict(targetFace, resolvedFaceIdx, false, true);
            double faceAreaMm2 = Convert.ToDouble(faceInfo["area_mm2"], CultureInfo.InvariantCulture);
            double expectedDeltaVolMm3 = faceAreaMm2 * depthMm;

            // Snapshot features before creating sketch
            var featsBeforeSketch = new HashSet<IFeature>();
            IFeature fw = (IFeature)doc.FirstFeature();
            while (fw != null) { featsBeforeSketch.Add(fw); fw = (IFeature)fw.GetNextFeature(); }

            // Open sketch directly on targetFace and Convert Entities (guaranteed exit in finally on exception)
            int segCount = 0;
            bool inSketch = false;
            try
            {
                doc.ClearSelection2(true);
                if (!((IEntity)targetFace).Select4(false, null))
                {
                    throw new InvalidOperationException("Hedef yuzey cizim acmak icin secilemedi.");
                }
                doc.SketchManager.InsertSketch(true);
                inSketch = true;
                ISketch activeSk = doc.SketchManager.ActiveSketch as ISketch;
                if (activeSk == null)
                {
                    throw new InvalidOperationException("Hedef yuzey uzerinde cizim acilamadi.");
                }

                doc.ClearSelection2(true);
                ((IEntity)targetFace).Select4(false, null);
                doc.SketchManager.SketchUseEdge3(false, false);

                object[] skSegs = activeSk.GetSketchSegments() as object[];
                segCount = skSegs != null ? skSegs.Length : 0;

                if (segCount == 0)
                {
                    doc.ClearSelection2(true);
                    object[] loops = targetFace.GetLoops() as object[];
                    if (loops != null)
                    {
                        foreach (object lo in loops)
                        {
                            ILoop2 loop = lo as ILoop2;
                            if (loop == null || !loop.IsOuter()) continue;
                            object[] edges = loop.GetEdges() as object[];
                            if (edges != null)
                            {
                                for (int ei = 0; ei < edges.Length; ei++)
                                {
                                    IEntity ent = edges[ei] as IEntity;
                                    if (ent != null) ent.Select4(ei > 0, null);
                                }
                            }
                            break;
                        }
                    }
                    doc.SketchManager.SketchUseEdge3(false, false);
                    skSegs = activeSk.GetSketchSegments() as object[];
                    segCount = skSegs != null ? skSegs.Length : 0;
                }
            }
            finally
            {
                if (inSketch && doc.SketchManager.ActiveSketch != null)
                {
                    try { doc.SketchManager.InsertSketch(true); } catch { }
                }
                try { doc.ClearSelection2(true); } catch { }
            }

            IFeature sketchFeat = null;
            IFeature fa = (IFeature)doc.FirstFeature();
            while (fa != null)
            {
                if (!featsBeforeSketch.Contains(fa) &&
                    string.Equals(fa.GetTypeName2(), "ProfileFeature", StringComparison.OrdinalIgnoreCase))
                {
                    sketchFeat = fa;
                }
                fa = (IFeature)fa.GetNextFeature();
            }

            if (sketchFeat == null || segCount == 0)
            {
                throw new InvalidOperationException(string.Format(
                    CultureInfo.InvariantCulture,
                    "Convert Entities ile yuzey konturu olusturulamadi (filter='{0}', segCount={1}).",
                    featureNameFilter ?? "", segCount));
            }

            if (!string.IsNullOrWhiteSpace(sketchName))
            {
                try { sketchFeat.Name = sketchName.Trim(); } catch { }
            }

            // Try extrude with Merge=true, UseFeatScope=true, UseAutoSelect=false scoped ONLY to main body
            double depthM = MmToMeters(depthMm);
            bool usedReverse = false;
            bool directionFlipped = false;
            IFeature extrudeFeat = null;
            double mainVolAfterMm3 = mainVolBeforeMm3;
            double deltaVolMm3 = 0.0;

            IFeatureManager fm;
            IModelView mv;
            FreezeViewportAndTree(doc, out fm, out mv);
            try
            {
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    ThrowIfCancelled();
                    bool revDir = (attempt == 1);
                    usedReverse = revDir;

                    IBody2 scopeBody = FindSolidBodyByScope(part, targetBodyScope);
                    if (scopeBody == null) throw new InvalidOperationException("Ana govde ekstrüzyon oncesi bulunamadi.");

                    doc.ClearSelection2(true);
                    if (!sketchFeat.Select2(false, 0))
                    {
                        throw new InvalidOperationException("Convert Entities cizimi secilemedi: " + sketchFeat.Name);
                    }

                    ISelectionMgr sm = (ISelectionMgr)doc.SelectionManager;
                    SelectData sd8 = (SelectData)sm.CreateSelectData();
                    if (sd8 != null) sd8.Mark = 8;
                    scopeBody.Select2(true, sd8);

                    extrudeFeat = doc.FeatureManager.FeatureExtrusion3(
                        true,               // Sd
                        false,              // Flip
                        revDir,             // Dir
                        (int)swEndConditions_e.swEndCondBlind,
                        0,
                        depthM,
                        0.0,
                        false, false, false, false,
                        0.0, 0.0,
                        false, false, false, false,
                        true,               // Merge = True
                        true,               // UseFeatScope = True
                        false,              // UseAutoSelect = False (ONLY selected main body!)
                        (int)swStartConditions_e.swStartSketchPlane,
                        0.0,
                        false);

                    doc.ClearSelection2(true);

                    if (extrudeFeat != null)
                    {
                        IBody2 scopeBodyCheck = FindSolidBodyByScope(part, targetBodyScope);
                        EnsureExtrudeBodyScope(doc, extrudeFeat, scopeBodyCheck);
                        doc.ForceRebuild3(false);

                        IBody2 mainAfter = FindSolidBodyByScope(part, "largest");
                        mainVolAfterMm3 = GetBodyVolumeMm3(mainAfter);
                        deltaVolMm3 = mainVolAfterMm3 - mainVolBeforeMm3;

                        if (!ensurePositiveVolumeDelta || deltaVolMm3 >= expectedDeltaVolMm3 * 0.5)
                        {
                            break;
                        }

                        Logger.Info(string.Format(
                            CultureInfo.InvariantCulture,
                            "ExtrudeFaceConvertEntities({0}): attempt {1} deltaVol={2:F1} mm3 < expected {3:F1} mm3 -> flipping direction.",
                            featureNameFilter ?? "", attempt, deltaVolMm3, expectedDeltaVolMm3));

                        doc.ClearSelection2(true);
                        extrudeFeat.Select2(false, 0);
                        doc.Extension.DeleteSelection2(0); // opts=0 keeps absorbed sketch!
                        doc.ClearSelection2(true);
                        doc.ForceRebuild3(false);
                        extrudeFeat = null;
                        directionFlipped = true;
                    }
                    else
                    {
                        directionFlipped = true;
                    }
                }
            }
            finally
            {
                RestoreViewportAndTree(fm, mv);
            }

            if (extrudeFeat == null)
            {
                throw new InvalidOperationException("Boss-Extrude olusturulamadi (filter='" + (featureNameFilter ?? "") + "').");
            }

            if (ensurePositiveVolumeDelta && deltaVolMm3 <= 0.0)
            {
                throw new InvalidOperationException(string.Format(
                    CultureInfo.InvariantCulture,
                    "Ekstruzyon her iki yonde de pozitif hacim artisi saglamadi (filter='{0}', deltaVol={1:F2} mm3).",
                    featureNameFilter ?? "", deltaVolMm3));
            }

            if (!string.IsNullOrWhiteSpace(featureName))
            {
                try { extrudeFeat.Name = featureName.Trim(); } catch { }
            }
            Logger.Info("ExtrudeFaceConvertEntities finished in " + sw.ElapsedMilliseconds + " ms: feat=" + extrudeFeat.Name);

            // Verify body count & glass body invariance
            object[] allBodiesAfter = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            int solidCountAfter = allBodiesAfter != null ? allBodiesAfter.Length : 0;
            IBody2 mainFinal = FindSolidBodyByScope(part, "largest");
            mainVolAfterMm3 = GetBodyVolumeMm3(mainFinal);
            deltaVolMm3 = mainVolAfterMm3 - mainVolBeforeMm3;

            double maxOtherVolDiffMm3 = 0.0;
            if (allBodiesAfter != null)
            {
                foreach (object o in allBodiesAfter)
                {
                    IBody2 b = o as IBody2;
                    if (b == null || string.Equals(b.Name, mainFinal.Name, StringComparison.OrdinalIgnoreCase)) continue;
                    double vNow = GetBodyVolumeMm3(b);
                    if (otherBodiesBefore.ContainsKey(b.Name))
                    {
                        double diff = Math.Abs(vNow - otherBodiesBefore[b.Name]);
                        if (diff > maxOtherVolDiffMm3) maxOtherVolDiffMm3 = diff;
                    }
                }
            }

            bool isWarn = false;
            int featErr = extrudeFeat.GetErrorCode2(out isWarn);
            int scopeCount = -1;
            bool scopeFlag = false;
            bool autoSelectFlag = true;
            try
            {
                IExtrudeFeatureData2 dChk = extrudeFeat.GetDefinition() as IExtrudeFeatureData2;
                if (dChk != null && dChk.AccessSelections(doc, null))
                {
                    scopeFlag = dChk.FeatureScope;
                    autoSelectFlag = dChk.AutoSelect;
                    scopeCount = dChk.GetFeatureScopeBodiesCount();
                    dChk.ReleaseSelectionAccess();
                }
            }
            catch { }

            return new Dictionary<string, object>
            {
                { "success", featErr == 0 && solidCountAfter == solidCountBefore && deltaVolMm3 > 0.0 && maxOtherVolDiffMm3 < 0.1 },
                { "feature_name", extrudeFeat.Name },
                { "sketch_name", sketchFeat.Name },
                { "converted_segment_count", segCount },
                { "source_feature_filter", featureNameFilter ?? "" },
                { "source_face_area_mm2", Math.Round(faceAreaMm2, 3) },
                { "source_face_normal", faceInfo["normal"] },
                { "depth_mm", depthMm },
                { "reverse_direction_used", usedReverse },
                { "direction_flipped", directionFlipped },
                { "main_body_vol_before_mm3", Math.Round(mainVolBeforeMm3, 2) },
                { "main_body_vol_after_mm3", Math.Round(mainVolAfterMm3, 2) },
                { "delta_vol_mm3", Math.Round(deltaVolMm3, 2) },
                { "expected_delta_vol_mm3", Math.Round(expectedDeltaVolMm3, 2) },
                { "delta_vol_ratio", expectedDeltaVolMm3 > 0 ? Math.Round(deltaVolMm3 / expectedDeltaVolMm3, 4) : 0.0 },
                { "solid_body_count_before", solidCountBefore },
                { "solid_body_count_after", solidCountAfter },
                { "max_other_body_vol_diff_mm3", Math.Round(maxOtherVolDiffMm3, 4) },
                { "feature_scope", scopeFlag },
                { "auto_select", autoSelectFlag },
                { "feature_scope_body_count", scopeCount },
                { "feature_error_code", featErr },
                { "feature_is_warning", isWarn }
            };
        }

        // 7b16c. Delete Face -> Delete and Patch (swFaceDelete_Patch) on selected faces of main solid body
        public Dictionary<string, object> DeleteFacePatch(
            List<int> faceIndices,
            string featureNameFilter,
            string targetBodyScope,
            int option,
            string newFeatureName)
        {
            Stopwatch sw = Stopwatch.StartNew();
            ISldWorks app;
            IModelDoc2 doc = GetActiveDocChecked(out app, (int)swDocumentTypes_e.swDocPART);
            if (doc.SketchManager.ActiveSketch != null)
            {
                doc.SketchManager.InsertSketch(true);
            }
            Logger.Info("DeleteFacePatch called (filter=" + (featureNameFilter ?? "") + ", option=" + option + ").");
            CadHudOverlay.UpdateStatus("ÇİZİYOR", "Yüzey silme/yama (Delete Face) uygulanıyor...", featureNameFilter ?? "Seçili yüzeyler", 75);

            IPartDoc part = (IPartDoc)doc;
            IBody2 mainBody = FindSolidBodyByScope(part, targetBodyScope);
            if (mainBody == null) throw new InvalidOperationException("Hedef kati govde bulunamadi.");

            object[] rawFaces = mainBody.GetFaces() as object[];
            if (rawFaces == null || rawFaces.Length == 0) throw new InvalidOperationException("Govdede yuzey yok.");

            double volBeforeMm3 = GetBodyVolumeMm3(mainBody);
            int facesBefore = rawFaces.Length;

            var toSelect = new List<IFace2>();
            if (faceIndices != null && faceIndices.Count > 0)
            {
                foreach (int idx in faceIndices)
                {
                    if (idx >= 0 && idx < rawFaces.Length)
                    {
                        IFace2 f = rawFaces[idx] as IFace2;
                        if (f != null) toSelect.Add(f);
                    }
                }
            }
            else if (!string.IsNullOrWhiteSpace(featureNameFilter))
            {
                for (int i = 0; i < rawFaces.Length; i++)
                {
                    IFace2 f = rawFaces[i] as IFace2;
                    if (f == null) continue;
                    string fn = "";
                    try { IFeature ff = f.GetFeature() as IFeature; if (ff != null) fn = ff.Name ?? ""; } catch { }
                    if (fn.IndexOf(featureNameFilter.Trim(), StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        toSelect.Add(f);
                    }
                }
            }

            if (toSelect.Count == 0)
            {
                throw new InvalidOperationException("DeleteFacePatch icin secilecek yuzey bulunamadi.");
            }

            var featsBefore = new HashSet<IFeature>();
            IFeature fw = (IFeature)doc.FirstFeature();
            while (fw != null) { featsBefore.Add(fw); fw = (IFeature)fw.GetNextFeature(); }

            bool ok = false;
            IFeatureManager fm;
            IModelView mv;
            FreezeViewportAndTree(doc, out fm, out mv);
            try
            {
                doc.ClearSelection2(true);
                for (int i = 0; i < toSelect.Count; i++)
                {
                    ((IEntity)toSelect[i]).Select4(i > 0, null);
                }

                ok = doc.Extension.InsertDeleteFace(option);
                if (!ok)
                {
                    doc.ClearSelection2(true);
                    for (int i = 0; i < toSelect.Count; i++)
                    {
                        ((IEntity)toSelect[i]).Select4(i > 0, null);
                    }
                    ok = doc.InsertDeleteFace2(option);
                }
                doc.ClearSelection2(true);
                doc.ForceRebuild3(false);
            }
            finally
            {
                RestoreViewportAndTree(fm, mv);
            }
            Logger.Info("DeleteFacePatch finished in " + sw.ElapsedMilliseconds + " ms (api_returned=" + ok + ").");

            IFeature newFeat = null;
            IFeature fa = (IFeature)doc.FirstFeature();
            while (fa != null)
            {
                if (!featsBefore.Contains(fa)) newFeat = fa;
                fa = (IFeature)fa.GetNextFeature();
            }

            if (newFeat != null && !string.IsNullOrWhiteSpace(newFeatureName))
            {
                try { newFeat.Name = newFeatureName.Trim(); } catch { }
            }

            IBody2 mainAfter = FindSolidBodyByScope(part, "largest");
            double volAfterMm3 = GetBodyVolumeMm3(mainAfter);
            int facesAfter = mainAfter != null ? mainAfter.GetFaceCount() : 0;
            object[] solidsAfter = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            object[] sheetsAfter = part.GetBodies2((int)swBodyType_e.swSheetBody, true) as object[];

            bool isWarn = false;
            int errCode = newFeat != null ? newFeat.GetErrorCode2(out isWarn) : -1;

            return new Dictionary<string, object>
            {
                { "success", ok && newFeat != null && errCode == 0 && (sheetsAfter == null || sheetsAfter.Length == 0) },
                { "api_returned", ok },
                { "feature_name", newFeat != null ? newFeat.Name : "" },
                { "feature_type", newFeat != null ? newFeat.GetTypeName2() : "" },
                { "selected_face_count", toSelect.Count },
                { "faces_before", facesBefore },
                { "faces_after", facesAfter },
                { "vol_before_mm3", Math.Round(volBeforeMm3, 2) },
                { "vol_after_mm3", Math.Round(volAfterMm3, 2) },
                { "delta_vol_mm3", Math.Round(volAfterMm3 - volBeforeMm3, 2) },
                { "solid_body_count", solidsAfter != null ? solidsAfter.Length : 0 },
                { "surface_body_count", sheetsAfter != null ? sheetsAfter.Length : 0 },
                { "feature_error_code", errCode },
                { "feature_is_warning", isWarn }
            };
        }

        // 7b17. General-purpose read-only CAD B-Rep, tree, contact, split-line flushness, mesh-enemy, and optional STEP AP214 round-trip audit
        public Dictionary<string, object> AuditCadModel(
            string stepFilePath = null,
            bool includeCheck3 = true,
            bool includeMeshEnemies = true,
            List<string> splitFeatureNames = null,
            string primaryBodyName = null,
            List<string> contactBodyNames = null,
            double bboxToleranceMm = 0.05)
        {
            Stopwatch sw = Stopwatch.StartNew();
            double tolMm = (bboxToleranceMm > 0.0 && !double.IsNaN(bboxToleranceMm) && !double.IsInfinity(bboxToleranceMm))
                ? bboxToleranceMm
                : 0.05;

            ISldWorks app;
            IModelDoc2 doc = GetActiveDocChecked(out app, (int)swDocumentTypes_e.swDocPART);
            if (doc.SketchManager.ActiveSketch != null)
            {
                doc.SketchManager.InsertSketch(true);
            }
            string origTitle = doc.GetTitle();
            string origPath = doc.GetPathName();

            Logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "AuditCadModel called: doc={0}, includeCheck3={1}, includeMesh={2}, step={3}",
                origTitle ?? "", includeCheck3, includeMeshEnemies, stepFilePath ?? ""));
            CadHudOverlay.UpdateStatus(
                "DOĞRULANIYOR",
                "Kapsamlı B-Rep / CAD denetimi çalışıyor...",
                string.IsNullOrWhiteSpace(stepFilePath) ? "Çok gövdeli B-Rep + Check3 denetimi" : "B-Rep + STEP AP214 roundtrip testi",
                65);

            IPartDoc part = (IPartDoc)doc;
            object[] solidBodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            object[] sheetBodies = part.GetBodies2((int)swBodyType_e.swSheetBody, true) as object[];
            int solidCount = solidBodies != null ? solidBodies.Length : 0;
            int surfaceCount = sheetBodies != null ? sheetBodies.Length : 0;

            IBody2 primaryBody = null;
            IBody2 largestBody = null;
            int maxFaces = -1;
            var allSolids = new List<IBody2>();
            if (solidBodies != null)
            {
                foreach (object sb in solidBodies)
                {
                    IBody2 b = sb as IBody2;
                    if (b == null) continue;
                    allSolids.Add(b);
                    if (!string.IsNullOrWhiteSpace(primaryBodyName) &&
                        string.Equals(b.Name ?? "", primaryBodyName.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        primaryBody = b;
                    }
                    int fc = b.GetFaceCount();
                    if (fc > maxFaces)
                    {
                        maxFaces = fc;
                        largestBody = b;
                    }
                }
            }
            if (primaryBody == null) primaryBody = largestBody;
            if (primaryBody == null) throw new InvalidOperationException("Aktif parcada ana kati govde bulunamadi.");

            var primaryFaces = new List<IFace2>();
            var primaryFaceInfos = new List<Dictionary<string, object>>();
            bool needSplitFaceScan = splitFeatureNames != null && splitFeatureNames.Count > 0;
            if (needSplitFaceScan)
            {
                object[] rawPrimaryFaces = primaryBody.GetFaces() as object[];
                if (rawPrimaryFaces != null)
                {
                    for (int i = 0; i < rawPrimaryFaces.Length; i++)
                    {
                        if ((i & 63) == 0) ThrowIfCancelled();
                        IFace2 f = rawPrimaryFaces[i] as IFace2;
                        if (f == null) continue;
                        primaryFaces.Add(f);
                        primaryFaceInfos.Add(BuildFaceInspectionDict(f, i, false, false));
                    }
                }
            }

            // =========================================================================
            // MULTI-BODY CONTACT & OVERLAP CHECK (against primaryBody)
            // =========================================================================
            var secondaryBodies = new List<IBody2>();
            var missingContactBodies = new List<string>();
            if (contactBodyNames != null && contactBodyNames.Count > 0)
            {
                foreach (string reqName in contactBodyNames)
                {
                    if (string.IsNullOrWhiteSpace(reqName)) continue;
                    IBody2 found = null;
                    foreach (IBody2 b in allSolids)
                    {
                        if (string.Equals(b.Name ?? "", reqName.Trim(), StringComparison.OrdinalIgnoreCase))
                        {
                            found = b;
                            break;
                        }
                    }
                    if (found != null) secondaryBodies.Add(found);
                    else missingContactBodies.Add(reqName.Trim());
                }
            }
            else
            {
                foreach (IBody2 b in allSolids)
                {
                    if (!object.ReferenceEquals(b, primaryBody))
                    {
                        secondaryBodies.Add(b);
                    }
                }
            }

            var contactChecks = new List<Dictionary<string, object>>();
            bool allContactsClean = (missingContactBodies.Count == 0);
            foreach (string mb in missingContactBodies)
            {
                contactChecks.Add(new Dictionary<string, object>
                {
                    { "body_name", mb },
                    { "found", false },
                    { "pass", false },
                    { "error", "Hedef ikincil govde bulunamadi." }
                });
            }

            foreach (IBody2 secBody in secondaryBodies)
            {
                ThrowIfCancelled();
                double sVolMm3 = 0.0, sAreaMm2 = 0.0;
                try
                {
                    double[] mp = secBody.GetMassProperties(0.0) as double[];
                    if (mp != null && mp.Length >= 5)
                    {
                        sVolMm3 = Math.Round(mp[3] * 1e9, 2);
                        sAreaMm2 = Math.Round(mp[4] * 1e6, 2);
                    }
                }
                catch { }

                int opErr;
                double overlapMm3 = ComputeBodyOverlapVolumeMm3(primaryBody, secBody, out opErr);
                double bodyClosestMm = -1.0;
                double[] ptPrimary = null, ptSec = null;
                try
                {
                    object pa = null, pb = null;
                    double dm = doc.ClosestDistance(primaryBody, secBody, out pa, out pb);
                    bodyClosestMm = Math.Round(MetersToMm(dm), 6);
                    double[] arrA = pa as double[];
                    double[] arrB = pb as double[];
                    if (arrA != null && arrA.Length >= 3) ptPrimary = new double[] { Math.Round(MetersToMm(arrA[0]), 4), Math.Round(MetersToMm(arrA[1]), 4), Math.Round(MetersToMm(arrA[2]), 4) };
                    if (arrB != null && arrB.Length >= 3) ptSec = new double[] { Math.Round(MetersToMm(arrB[0]), 4), Math.Round(MetersToMm(arrB[1]), 4), Math.Round(MetersToMm(arrB[2]), 4) };
                }
                catch { }

                bool cPass = (overlapMm3 <= 0.01) && (bodyClosestMm >= 0.0);
                if (!cPass) allContactsClean = false;

                contactChecks.Add(new Dictionary<string, object>
                {
                    { "body_name", secBody.Name },
                    { "found", true },
                    { "volume_mm3", sVolMm3 },
                    { "surface_area_mm2", sAreaMm2 },
                    { "closest_distance_to_primary_mm", bodyClosestMm },
                    { "closest_pt_primary_mm", ptPrimary },
                    { "closest_pt_secondary_mm", ptSec },
                    { "overlap_with_primary_mm3", overlapMm3 },
                    { "overlap_op_err", opErr },
                    { "pass", cPass }
                });
            }

            // =========================================================================
            // OPTIONAL SPLIT-LINE PLANARITY / FLUSHNESS CHECK (user-supplied feature names)
            // =========================================================================
            var splitFeatureChecks = new List<Dictionary<string, object>>();
            bool allSplitFeaturesPass = true;
            if (splitFeatureNames != null && splitFeatureNames.Count > 0)
            {
                foreach (string splitName in splitFeatureNames)
                {
                    if (string.IsNullOrWhiteSpace(splitName)) continue;
                    ThrowIfCancelled();
                    string vn = splitName.Trim();
                    IFace2 splitFace = null;
                    Dictionary<string, object> splitInfo = null;
                    double smallestArea = double.MaxValue;
                    int matchingFaceCount = 0;

                    for (int i = 0; i < primaryFaces.Count; i++)
                    {
                        string fn = Convert.ToString(primaryFaceInfos[i]["feature_name"]);
                        if (!string.Equals(fn, vn, StringComparison.OrdinalIgnoreCase)) continue;
                        matchingFaceCount++;
                        double ar = Convert.ToDouble(primaryFaceInfos[i]["area_mm2"], CultureInfo.InvariantCulture);
                        if (ar < smallestArea)
                        {
                            smallestArea = ar;
                            splitFace = primaryFaces[i];
                            splitInfo = primaryFaceInfos[i];
                        }
                    }

                    if (splitFace == null)
                    {
                        allSplitFeaturesPass = false;
                        splitFeatureChecks.Add(new Dictionary<string, object>
                        {
                            { "feature_name", vn },
                            { "found", false },
                            { "pass", false }
                        });
                        continue;
                    }

                    string st = Convert.ToString(splitInfo["surface_type"]);
                    double[] vNorm = splitInfo["normal"] as double[];
                    double[] vCenter = splitInfo["center_mm"] as double[];
                    double maxPlaneDevMm = 0.0;
                    if (st == "Plane" && vNorm != null && vCenter != null)
                    {
                        float[] tris = splitFace.GetTessTriangles(true) as float[];
                        if (tris != null)
                        {
                            for (int vi = 0; vi < tris.Length / 3; vi++)
                            {
                                double dx = tris[vi * 3] * 1000.0 - vCenter[0];
                                double dy = tris[vi * 3 + 1] * 1000.0 - vCenter[1];
                                double dz = tris[vi * 3 + 2] * 1000.0 - vCenter[2];
                                double dev = Math.Abs(dx * vNorm[0] + dy * vNorm[1] + dz * vNorm[2]);
                                if (dev > maxPlaneDevMm) maxPlaneDevMm = dev;
                            }
                        }
                    }

                    double minEdgeMm = double.MaxValue;
                    try
                    {
                        object[] sEdges = splitFace.GetEdges() as object[];
                        if (sEdges != null)
                        {
                            foreach (object eo in sEdges)
                            {
                                IEdge ed = eo as IEdge;
                                if (ed == null) continue;
                                double el = ComputeEdgeLengthMm(ed);
                                if (el > 0.0 && el < minEdgeMm) minEdgeMm = el;
                            }
                        }
                    }
                    catch { }

                    bool fPass = (st == "BSplineSurface") || (maxPlaneDevMm < 0.01);
                    if (!fPass) allSplitFeaturesPass = false;

                    splitFeatureChecks.Add(new Dictionary<string, object>
                    {
                        { "feature_name", vn },
                        { "found", true },
                        { "surface_type", st },
                        { "smallest_face_area_mm2", smallestArea },
                        { "matching_face_count", matchingFaceCount },
                        { "min_edge_mm", minEdgeMm < 1e9 ? Math.Round(minEdgeMm, 4) : -1.0 },
                        { "max_out_of_plane_mm", Math.Round(maxPlaneDevMm, 6) },
                        { "bbox_min_mm", splitInfo["bbox_min_mm"] },
                        { "bbox_max_mm", splitInfo["bbox_max_mm"] },
                        { "normal", vNorm },
                        { "pass", fPass }
                    });
                }
            }

            // =========================================================================
            // OPTIONAL STEP AP214 ROUND-TRIP TEST (runs when stepFilePath is supplied)
            // =========================================================================
            var stepRoundtrip = new Dictionary<string, object>();
            bool stepPass = true;
            if (!string.IsNullOrWhiteSpace(stepFilePath))
            {
                string resolvedStep = stepFilePath.Trim();
                if (!Path.IsPathRooted(resolvedStep))
                {
                    resolvedStep = Path.Combine(_defaultOutputDir, resolvedStep);
                }

                if (!File.Exists(resolvedStep))
                {
                    stepPass = false;
                    stepRoundtrip["checked"] = true;
                    stepRoundtrip["pass"] = false;
                    stepRoundtrip["error"] = "STEP dosyasi bulunamadi: " + resolvedStep;
                }
                else
                {
                    var nativeBodiesSnap = new List<Dictionary<string, object>>();
                    double nMinX = double.MaxValue, nMinY = double.MaxValue, nMinZ = double.MaxValue;
                    double nMaxX = double.MinValue, nMaxY = double.MinValue, nMaxZ = double.MinValue;
                    foreach (IBody2 b in allSolids)
                    {
                        ThrowIfCancelled();
                        double[] bMin, bMax;
                        GetExactBodyExtremesMm(b, out bMin, out bMax);
                        double[] mp = b.GetMassProperties(0.0) as double[];
                        if (bMin != null && bMax != null)
                        {
                            if (bMin[0] < nMinX) nMinX = bMin[0]; if (bMin[1] < nMinY) nMinY = bMin[1]; if (bMin[2] < nMinZ) nMinZ = bMin[2];
                            if (bMax[0] > nMaxX) nMaxX = bMax[0]; if (bMax[1] > nMaxY) nMaxY = bMax[1]; if (bMax[2] > nMaxZ) nMaxZ = bMax[2];
                        }
                        nativeBodiesSnap.Add(new Dictionary<string, object>
                        {
                            { "name", b.Name ?? "" },
                            { "volume_mm3", mp != null && mp.Length >= 4 ? Math.Round(mp[3] * 1e9, 2) : 0.0 },
                            { "exact_bbox_min_mm", bMin },
                            { "exact_bbox_max_mm", bMax }
                        });
                    }

                    stepRoundtrip["checked"] = true;
                    stepRoundtrip["step_path"] = resolvedStep;
                    IModelDoc2 impDoc = null;
                    string impTitle = null;
                    try
                    {
                        object impData = app.GetImportFileData(resolvedStep);
                        int impErr = 0;
                        impDoc = app.LoadFile4(resolvedStep, "r", impData, ref impErr) as IModelDoc2;
                        stepRoundtrip["loadfile4_error_code"] = impErr;
                        if (impDoc == null)
                        {
                            stepPass = false;
                            stepRoundtrip["pass"] = false;
                            stepRoundtrip["error"] = "STEP dosyasi SolidWorks LoadFile4 ile acilamadi.";
                        }
                        else
                        {
                            impTitle = impDoc.GetTitle();
                            int docType = impDoc.GetType();
                            stepRoundtrip["imported_title"] = impTitle;
                            stepRoundtrip["imported_doc_type"] = docType == (int)swDocumentTypes_e.swDocPART ? "Part" : (docType == (int)swDocumentTypes_e.swDocASSEMBLY ? "Assembly" : "Other_" + docType);

                            var impBodiesList = new List<Dictionary<string, object>>();
                            int impSolidCount = 0;
                            int impSurfCount = 0;
                            int impTotalCheck3 = 0;
                            double iMinX = double.MaxValue, iMinY = double.MaxValue, iMinZ = double.MaxValue;
                            double iMaxX = double.MinValue, iMaxY = double.MinValue, iMaxZ = double.MinValue;

                            if (docType == (int)swDocumentTypes_e.swDocPART)
                            {
                                IPartDoc impPart = (IPartDoc)impDoc;
                                object[] iSolids = impPart.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
                                object[] iSheets = impPart.GetBodies2((int)swBodyType_e.swSheetBody, true) as object[];
                                impSolidCount = iSolids != null ? iSolids.Length : 0;
                                impSurfCount = iSheets != null ? iSheets.Length : 0;
                                if (iSolids != null)
                                {
                                    foreach (object sb in iSolids)
                                    {
                                        ThrowIfCancelled();
                                        IBody2 b = sb as IBody2;
                                        if (b == null) continue;
                                        int ivF = 0, ivE = 0, opE = 0;
                                        int c3 = includeCheck3 ? CountBodyCheck3Faults(b, out ivF, out ivE, out opE) : 0;
                                        impTotalCheck3 += c3;
                                        double[] bMin, bMax;
                                        GetExactBodyExtremesMm(b, out bMin, out bMax);
                                        double[] mp = b.GetMassProperties(0.0) as double[];
                                        if (bMin != null && bMax != null)
                                        {
                                            if (bMin[0] < iMinX) iMinX = bMin[0]; if (bMin[1] < iMinY) iMinY = bMin[1]; if (bMin[2] < iMinZ) iMinZ = bMin[2];
                                            if (bMax[0] > iMaxX) iMaxX = bMax[0]; if (bMax[1] > iMaxY) iMaxY = bMax[1]; if (bMax[2] > iMaxZ) iMaxZ = bMax[2];
                                        }
                                        impBodiesList.Add(new Dictionary<string, object>
                                        {
                                            { "name", b.Name ?? "" },
                                            { "face_count", b.GetFaceCount() },
                                            { "edge_count", b.GetEdgeCount() },
                                            { "volume_mm3", mp != null && mp.Length >= 4 ? Math.Round(mp[3] * 1e9, 2) : 0.0 },
                                            { "surface_area_mm2", mp != null && mp.Length >= 5 ? Math.Round(mp[4] * 1e6, 2) : 0.0 },
                                            { "check3_fault_count", c3 },
                                            { "invalid_faces", ivF },
                                            { "invalid_edges", ivE },
                                            { "open_edges", opE },
                                            { "exact_bbox_min_mm", bMin },
                                            { "exact_bbox_max_mm", bMax }
                                        });
                                    }
                                }
                            }

                            var perBodyDeltas = new List<Dictionary<string, object>>();
                            var usedImpIndices = new HashSet<int>();
                            double maxPerBodyBboxDeltaMm = 0.0;
                            foreach (var nb in nativeBodiesSnap)
                            {
                                string nName = Convert.ToString(nb["name"]);
                                double[] nbMin = nb["exact_bbox_min_mm"] as double[];
                                double[] nbMax = nb["exact_bbox_max_mm"] as double[];
                                double nVol = Convert.ToDouble(nb["volume_mm3"], CultureInfo.InvariantCulture);

                                int matchedIdx = -1;
                                for (int idx = 0; idx < impBodiesList.Count; idx++)
                                {
                                    if (usedImpIndices.Contains(idx)) continue;
                                    string iName = Convert.ToString(impBodiesList[idx]["name"]);
                                    if (string.Equals(iName, nName, StringComparison.OrdinalIgnoreCase) ||
                                        iName.StartsWith(nName + "[", StringComparison.OrdinalIgnoreCase))
                                    {
                                        matchedIdx = idx;
                                        break;
                                    }
                                }
                                if (matchedIdx >= 0)
                                {
                                    usedImpIndices.Add(matchedIdx);
                                    var matched = impBodiesList[matchedIdx];
                                    double[] ibMin = matched["exact_bbox_min_mm"] as double[];
                                    double[] ibMax = matched["exact_bbox_max_mm"] as double[];
                                    double iVol = Convert.ToDouble(matched["volume_mm3"], CultureInfo.InvariantCulture);
                                    double md = 0.0;
                                    if (nbMin != null && nbMax != null && ibMin != null && ibMax != null)
                                    {
                                        for (int k = 0; k < 3; k++)
                                        {
                                            md = Math.Max(md, Math.Abs(ibMin[k] - nbMin[k]));
                                            md = Math.Max(md, Math.Abs(ibMax[k] - nbMax[k]));
                                        }
                                    }
                                    md = Math.Round(md, 4);
                                    if (md > maxPerBodyBboxDeltaMm) maxPerBodyBboxDeltaMm = md;
                                    double volDiffPct = nVol > 0 ? Math.Round(Math.Abs(iVol - nVol) / nVol * 100.0, 5) : 0.0;
                                    perBodyDeltas.Add(new Dictionary<string, object>
                                    {
                                        { "native_name", nName },
                                        { "imported_name", matched["name"] },
                                        { "exact_bbox_max_delta_mm", md },
                                        { "native_volume_mm3", nVol },
                                        { "imported_volume_mm3", iVol },
                                        { "volume_diff_pct", volDiffPct }
                                    });
                                }
                            }

                            double[] natMin = new double[] { Math.Round(nMinX, 4), Math.Round(nMinY, 4), Math.Round(nMinZ, 4) };
                            double[] natMax = new double[] { Math.Round(nMaxX, 4), Math.Round(nMaxY, 4), Math.Round(nMaxZ, 4) };
                            double[] impMin = new double[] { Math.Round(iMinX, 4), Math.Round(iMinY, 4), Math.Round(iMinZ, 4) };
                            double[] impMax = new double[] { Math.Round(iMaxX, 4), Math.Round(iMaxY, 4), Math.Round(iMaxZ, 4) };
                            double maxBboxDeltaMm = 0.0;
                            if (nativeBodiesSnap.Count > 0 && impBodiesList.Count > 0)
                            {
                                for (int k = 0; k < 3; k++)
                                {
                                    maxBboxDeltaMm = Math.Max(maxBboxDeltaMm, Math.Abs(impMin[k] - natMin[k]));
                                    maxBboxDeltaMm = Math.Max(maxBboxDeltaMm, Math.Abs(impMax[k] - natMax[k]));
                                }
                            }
                            maxBboxDeltaMm = Math.Round(maxBboxDeltaMm, 4);

                            stepPass = (impSolidCount == solidCount) && (impSurfCount == surfaceCount)
                                && (!includeCheck3 || impTotalCheck3 == 0)
                                && (maxBboxDeltaMm < tolMm) && (maxPerBodyBboxDeltaMm < tolMm);

                            stepRoundtrip["imported_solid_body_count"] = impSolidCount;
                            stepRoundtrip["imported_surface_body_count"] = impSurfCount;
                            stepRoundtrip["imported_total_check3_faults"] = impTotalCheck3;
                            stepRoundtrip["native_exact_global_bbox_min_mm"] = natMin;
                            stepRoundtrip["native_exact_global_bbox_max_mm"] = natMax;
                            stepRoundtrip["imported_exact_global_bbox_min_mm"] = impMin;
                            stepRoundtrip["imported_exact_global_bbox_max_mm"] = impMax;
                            stepRoundtrip["global_exact_bbox_max_delta_mm"] = maxBboxDeltaMm;
                            stepRoundtrip["per_body_exact_bbox_max_delta_mm"] = maxPerBodyBboxDeltaMm;
                            stepRoundtrip["per_body_comparison"] = perBodyDeltas;
                            stepRoundtrip["imported_bodies"] = impBodiesList;
                            stepRoundtrip["pass"] = stepPass;
                        }
                    }
                    finally
                    {
                        if (!string.IsNullOrEmpty(impTitle))
                        {
                            try { app.CloseDoc(impTitle); } catch { }
                        }
                        try
                        {
                            int actErr = 0;
                            app.ActivateDoc3(origTitle, false, 0, ref actErr);
                        }
                        catch { }
                    }
                }
            }
            else
            {
                stepRoundtrip["checked"] = false;
                stepRoundtrip["skipped"] = true;
            }

            // =========================================================================
            // FEATURE TREE HEALTH + PER-BODY B-REP CHECK3 + OPTIONAL MESH ENEMIES
            // =========================================================================
            var treeIssues = new List<Dictionary<string, object>>();
            int treeFeatureCount = 0;
            IFeature ftWalk = (IFeature)doc.FirstFeature();
            while (ftWalk != null)
            {
                treeFeatureCount++;
                try
                {
                    bool isWarn = false;
                    int ec = ftWalk.GetErrorCode2(out isWarn);
                    if (ec != 0)
                    {
                        treeIssues.Add(new Dictionary<string, object>
                        {
                            { "feature_name", ftWalk.Name },
                            { "feature_type", ftWalk.GetTypeName2() },
                            { "error_code", ec },
                            { "is_warning", isWarn }
                        });
                    }
                }
                catch { }
                ftWalk = (IFeature)ftWalk.GetNextFeature();
            }

            var perBodyDetailed = new List<Dictionary<string, object>>();
            var allEdgesWithBody = new List<Dictionary<string, object>>();
            var sliverFacesBelow50 = new List<Dictionary<string, object>>();
            int totalCheck3Faults = 0;
            int totalEdgesLt2 = 0, totalEdgesLt1 = 0;
            double globalMinDihedral = 180.0;
            var fNormCache = new Dictionary<long, FaceNormCache>();

            foreach (IBody2 b in allSolids)
            {
                ThrowIfCancelled();
                bool isPrimary = object.ReferenceEquals(b, primaryBody);
                int ivF = 0, ivE = 0, opE = 0;
                int c3 = includeCheck3 ? CountBodyCheck3Faults(b, out ivF, out ivE, out opE) : 0;
                totalCheck3Faults += c3;
                double[] bMin, bMax;
                GetExactBodyExtremesMm(b, out bMin, out bMax);
                double volM3 = 0.0, areaM2 = 0.0;
                try
                {
                    double[] mp = b.GetMassProperties(0.0) as double[];
                    if (mp != null && mp.Length >= 5) { volM3 = mp[3]; areaM2 = mp[4]; }
                }
                catch { }

                int bLt2 = 0, bLt1 = 0;
                if (includeMeshEnemies)
                {
                    object[] bEdges = b.GetEdges() as object[];
                    if (bEdges != null)
                    {
                        for (int ei = 0; ei < bEdges.Length; ei++)
                        {
                            if ((ei & 127) == 0) ThrowIfCancelled();
                            IEdge ed = bEdges[ei] as IEdge;
                            if (ed == null) continue;
                            double lenMm; double[] midM;
                            ComputeEdgeLengthAndMidpointMm(ed, out lenMm, out midM);
                            double[] midMm = midM != null
                                ? new double[] { Math.Round(MetersToMm(midM[0]), 3), Math.Round(MetersToMm(midM[1]), 3), Math.Round(MetersToMm(midM[2]), 3) }
                                : new double[] { 0, 0, 0 };
                            if (lenMm < 2.0) { bLt2++; totalEdgesLt2++; }
                            if (lenMm < 1.0) { bLt1++; totalEdgesLt1++; }
                            allEdgesWithBody.Add(new Dictionary<string, object>
                            {
                                { "body_name", b.Name },
                                { "len_mm", Math.Round(lenMm, 4) },
                                { "mid_mm", midMm }
                            });
                            int adjCnt;
                            double ang = ComputeEdgeInteriorAngleDegFast(ed, midM, fNormCache, out adjCnt);
                            if (ang >= 0.0 && ang < globalMinDihedral) globalMinDihedral = ang;
                        }
                    }

                    object[] bFaces = b.GetFaces() as object[];
                    if (bFaces != null)
                    {
                        for (int fi = 0; fi < bFaces.Length; fi++)
                        {
                            if ((fi & 127) == 0) ThrowIfCancelled();
                            IFace2 f = bFaces[fi] as IFace2;
                            if (f == null) continue;
                            double aMm2 = f.GetArea() * 1e6;
                            if (aMm2 < 50.0)
                            {
                                string fn = "";
                                try { IFeature ff = f.GetFeature() as IFeature; if (ff != null) fn = ff.Name ?? ""; } catch { }
                                sliverFacesBelow50.Add(new Dictionary<string, object>
                                {
                                    { "body_name", b.Name },
                                    { "face_index", fi },
                                    { "feature_name", fn },
                                    { "area_mm2", Math.Round(aMm2, 4) }
                                });
                            }
                        }
                    }
                }

                perBodyDetailed.Add(new Dictionary<string, object>
                {
                    { "name", b.Name },
                    { "role", isPrimary ? "primary" : "secondary" },
                    { "volume_m3", Math.Round(volM3, 7) },
                    { "surface_area_m2", Math.Round(areaM2, 6) },
                    { "surface_area_mm2", Math.Round(areaM2 * 1e6, 2) },
                    { "face_count", b.GetFaceCount() },
                    { "edge_count", b.GetEdgeCount() },
                    { "bbox_mm", new Dictionary<string, object>
                        {
                            { "x_min", bMin != null ? bMin[0] : 0.0 }, { "x_max", bMax != null ? bMax[0] : 0.0 },
                            { "y_min", bMin != null ? bMin[1] : 0.0 }, { "y_max", bMax != null ? bMax[1] : 0.0 },
                            { "z_min", bMin != null ? bMin[2] : 0.0 }, { "z_max", bMax != null ? bMax[2] : 0.0 }
                        }
                    },
                    { "check3", new Dictionary<string, object>
                        {
                            { "checked", includeCheck3 },
                            { "invalid_faces", ivF },
                            { "invalid_edges", ivE },
                            { "open_surfaces", opE },
                            { "total_faults", c3 }
                        }
                    },
                    { "edges_below_2mm", bLt2 },
                    { "edges_below_1mm", bLt1 }
                });
            }

            allEdgesWithBody.Sort((a, b) => Convert.ToDouble(a["len_mm"], CultureInfo.InvariantCulture).CompareTo(Convert.ToDouble(b["len_mm"], CultureInfo.InvariantCulture)));
            var shortest10 = allEdgesWithBody.Count > 10 ? allEdgesWithBody.GetRange(0, 10) : allEdgesWithBody;

            bool overallPass = (treeIssues.Count == 0) && (totalCheck3Faults == 0) && allContactsClean && allSplitFeaturesPass && stepPass;
            Logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "AuditCadModel finished in {0} ms: pass={1}, solids={2}, faults={3}",
                sw.ElapsedMilliseconds, overallPass, solidCount, totalCheck3Faults));

            return new Dictionary<string, object>
            {
                { "success", overallPass },
                { "status", overallPass ? "Basarili" : "Sorunlu" },
                { "audited_document", origTitle },
                { "audited_path", origPath },
                { "primary_body_name", primaryBody.Name },
                { "solid_body_count", solidCount },
                { "surface_body_count", surfaceCount },
                { "tree_feature_count", treeFeatureCount },
                { "tree_errors_and_warnings", treeIssues },
                { "total_check3_faults", totalCheck3Faults },
                { "bodies_detailed", perBodyDetailed },
                { "contact_checks_pass", allContactsClean },
                { "contact_checks", contactChecks },
                { "split_feature_checks_pass", allSplitFeaturesPass },
                { "split_feature_checks", splitFeatureChecks },
                { "mesh_enemies", new Dictionary<string, object>
                    {
                        { "checked", includeMeshEnemies },
                        { "total_edges_below_2mm", totalEdgesLt2 },
                        { "total_edges_below_1mm", totalEdgesLt1 },
                        { "shortest_10_edges", shortest10 },
                        { "sliver_faces_below_50mm2_count", sliverFacesBelow50.Count },
                        { "sliver_faces_below_50mm2", sliverFacesBelow50 },
                        { "min_dihedral_angle_deg", Math.Round(globalMinDihedral, 2) }
                    }
                },
                { "step_roundtrip", stepRoundtrip },
                { "elapsed_ms", sw.ElapsedMilliseconds }
            };
        }

        private static void GetExactBodyExtremesMm(IBody2 body, out double[] minMm, out double[] maxMm)
        {
            minMm = null;
            maxMm = null;
            if (body == null) return;
            try
            {
                double x, y, z;
                double minX = 0, maxX = 0, minY = 0, maxY = 0, minZ = 0, maxZ = 0;
                bool ok = body.GetExtremePoint(-1, 0, 0, out x, out y, out z);
                if (ok) minX = MetersToMm(x);
                if (ok && (ok = body.GetExtremePoint(1, 0, 0, out x, out y, out z))) maxX = MetersToMm(x);
                if (ok && (ok = body.GetExtremePoint(0, -1, 0, out x, out y, out z))) minY = MetersToMm(y);
                if (ok && (ok = body.GetExtremePoint(0, 1, 0, out x, out y, out z))) maxY = MetersToMm(y);
                if (ok && (ok = body.GetExtremePoint(0, 0, -1, out x, out y, out z))) minZ = MetersToMm(z);
                if (ok && (ok = body.GetExtremePoint(0, 0, 1, out x, out y, out z))) maxZ = MetersToMm(z);
                if (ok)
                {
                    minMm = new double[] { Math.Round(minX, 4), Math.Round(minY, 4), Math.Round(minZ, 4) };
                    maxMm = new double[] { Math.Round(maxX, 4), Math.Round(maxY, 4), Math.Round(maxZ, 4) };
                    return;
                }
            }
            catch { }

            try
            {
                double[] box = body.GetBodyBox() as double[];
                if (box != null && box.Length >= 6)
                {
                    minMm = new double[] { Math.Round(MetersToMm(box[0]), 4), Math.Round(MetersToMm(box[1]), 4), Math.Round(MetersToMm(box[2]), 4) };
                    maxMm = new double[] { Math.Round(MetersToMm(box[3]), 4), Math.Round(MetersToMm(box[4]), 4), Math.Round(MetersToMm(box[5]), 4) };
                }
            }
            catch { }
        }

        private static double ComputeEdgeLengthMm(IEdge edge)
        {
            if (edge == null) return 0.0;
            try
            {
                ICurve curve = edge.GetCurve() as ICurve;
                ICurveParamData cpd = edge.GetCurveParams3() as ICurveParamData;
                if (curve != null && cpd != null)
                {
                    double lenM = curve.GetLength3(cpd.UMinValue, cpd.UMaxValue);
                    if (lenM > 0.0) return MetersToMm(lenM);
                }
            }
            catch { }
            try
            {
                IVertex sv = edge.GetStartVertex() as IVertex;
                IVertex ev = edge.GetEndVertex() as IVertex;
                if (sv != null && ev != null)
                {
                    double[] p1 = sv.GetPoint() as double[];
                    double[] p2 = ev.GetPoint() as double[];
                    if (p1 != null && p2 != null && p1.Length >= 3 && p2.Length >= 3)
                    {
                        return MetersToMm(Math.Sqrt(Math.Pow(p2[0] - p1[0], 2) + Math.Pow(p2[1] - p1[1], 2) + Math.Pow(p2[2] - p1[2], 2)));
                    }
                }
            }
            catch { }
            return 0.0;
        }

        private static double ComputeEdgeInteriorAngleDeg(IEdge edge, double[] midM)
        {
            if (edge == null || midM == null) return -1.0;
            try
            {
                object[] adjFaces = edge.GetTwoAdjacentFaces2() as object[];
                if (adjFaces == null || adjFaces.Length < 2) return -1.0;
                IFace2 f1 = adjFaces[0] as IFace2;
                IFace2 f2 = adjFaces[1] as IFace2;
                if (f1 == null || f2 == null || object.ReferenceEquals(f1, f2)) return -1.0;
                double[] n1 = EvaluateFaceNormalAtPoint(f1, midM);
                double[] n2 = EvaluateFaceNormalAtPoint(f2, midM);
                if (n1 == null || n2 == null) return -1.0;
                double dot = n1[0] * n2[0] + n1[1] * n2[1] + n1[2] * n2[2];
                if (dot > 1.0) dot = 1.0;
                if (dot < -1.0) dot = -1.0;
                double normalAngleDeg = Math.Acos(dot) * 180.0 / Math.PI;
                return 180.0 - normalAngleDeg;
            }
            catch
            {
                return -1.0;
            }
        }

        // 7c. Create (or use active) Assembly document and insert components with position, visibility & transparency
        public Dictionary<string, object> CreateAssemblyAndAddComponents(
            bool createNew,
            string customTemplatePath,
            List<Dictionary<string, object>> componentSpecs)
        {
            Logger.Info(string.Format("CreateAssemblyAndAddComponents called: createNew={0}, components={1}",
                createNew, componentSpecs != null ? componentSpecs.Count : 0));
            CadHudOverlay.UpdateStatus(
                "ÇİZİYOR",
                "Montaj ortamı kuruluyor...",
                "Bileşenler sahneye yerleştiriliyor",
                45);

            ISldWorks app = GetConnectedApp(true, true);
            IModelDoc2 doc = null;

            if (!createNew)
            {
                IModelDoc2 activeDoc = app.ActiveDoc as IModelDoc2;
                if (activeDoc != null && activeDoc.GetType() == (int)swDocumentTypes_e.swDocASSEMBLY)
                {
                    doc = activeDoc;
                }
            }

            string templateUsed = "";
            if (doc == null)
            {
                templateUsed = ResolveTemplatePath(app, customTemplatePath, true);
                Logger.Info("Using Assembly template: " + templateUsed);

                object newDocObj = app.NewDocument(templateUsed, 0, 0.0, 0.0);
                doc = newDocObj as IModelDoc2;
                if (doc == null)
                {
                    doc = app.ActiveDoc as IModelDoc2;
                }
                if (doc == null || doc.GetType() != (int)swDocumentTypes_e.swDocASSEMBLY)
                {
                    throw new InvalidOperationException("Yeni Montaj (Assembly) belgesi olusturulamadi. Sablon: " + templateUsed);
                }

                try
                {
                    doc.Extension.SetUserPreferenceInteger(
                        (int)swUserPreferenceIntegerValue_e.swUnitSystem,
                        (int)swUserPreferenceOption_e.swDetailingNoOptionSpecified,
                        (int)swUnitSystem_e.swUnitSystem_MMGS);
                }
                catch (Exception ex)
                {
                    Logger.Warn("Could not set assembly MMGS preference: " + ex.Message);
                }
            }

            IAssemblyDoc assyDoc = doc as IAssemblyDoc;
            if (assyDoc == null)
            {
                throw new InvalidOperationException("Belge IAssemblyDoc arayuzune donusturulemedi.");
            }

            string assyTitle = doc.GetTitle();
            var addedComponents = new List<Dictionary<string, object>>();

            if (componentSpecs != null)
            {
                foreach (Dictionary<string, object> spec in componentSpecs)
                {
                    if (spec == null) continue;

                    string rawPath = ReadDictString(spec, "path", ReadDictString(spec, "file_path", ""));
                    if (string.IsNullOrWhiteSpace(rawPath))
                    {
                        throw new ArgumentException("Her bilesen kaydinda 'path' (veya 'file_path') belirtilmelidir.");
                    }

                    string compPath = ResolveComponentFilePath(rawPath);
                    double xMm = ReadDictDouble(spec, "x_mm", 0.0);
                    double yMm = ReadDictDouble(spec, "y_mm", 0.0);
                    double zMm = ReadDictDouble(spec, "z_mm", 0.0);
                    bool visible = ReadDictBool(spec, "visible", true);
                    bool hasTransparent = spec.ContainsKey("transparent") && spec["transparent"] != null;
                    bool transparent = ReadDictBool(spec, "transparent", false);
                    bool hasFixed = spec.ContainsKey("fixed") && spec["fixed"] != null;
                    bool fixedFlag = ReadDictBool(spec, "fixed", false);
                    string cfgName = ReadDictString(spec, "configuration", "");

                    // SolidWorks AddComponent5 requires the referenced component file to already be open
                    int compDocType = compPath.EndsWith(".sldasm", StringComparison.OrdinalIgnoreCase)
                        ? (int)swDocumentTypes_e.swDocASSEMBLY
                        : (int)swDocumentTypes_e.swDocPART;

                    object alreadyOpen = null;
                    try { alreadyOpen = app.GetOpenDocumentByName(compPath); } catch { }
                    if (alreadyOpen == null)
                    {
                        int openErr = 0;
                        int openWarn = 0;
                        IModelDoc2 openedCompDoc = app.OpenDoc6(
                            compPath,
                            compDocType,
                            (int)swOpenDocOptions_e.swOpenDocOptions_Silent,
                            "",
                            ref openErr,
                            ref openWarn);
                        if (openedCompDoc == null)
                        {
                            throw new InvalidOperationException("Bilesen dosyasi acilamadi: " + compPath);
                        }
                    }

                    int actErr = 0;
                    app.ActivateDoc3(assyTitle, false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref actErr);

                    IComponent2 comp = assyDoc.AddComponent5(
                        compPath,
                        (int)swAddComponentConfigOptions_e.swAddComponentConfigOptions_CurrentSelectedConfig,
                        "",
                        !string.IsNullOrEmpty(cfgName),
                        cfgName,
                        MmToMeters(xMm),
                        MmToMeters(yMm),
                        MmToMeters(zMm));

                    if (comp == null)
                    {
                        comp = assyDoc.AddComponent4(
                            compPath,
                            cfgName,
                            MmToMeters(xMm),
                            MmToMeters(yMm),
                            MmToMeters(zMm));
                    }

                    if (comp == null)
                    {
                        throw new InvalidOperationException("Bilesen montaja eklenemedi: " + compPath);
                    }

                    try
                    {
                        comp.Visible = visible
                            ? (int)swComponentVisibilityState_e.swComponentVisible
                            : (int)swComponentVisibilityState_e.swComponentHidden;
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn("Component visibility update failed for " + comp.Name2 + ": " + ex.Message);
                    }

                    if (hasTransparent || transparent)
                    {
                        doc.ClearSelection2(true);
                        if (comp.Select4(false, null, false))
                        {
                            assyDoc.SetComponentTransparent(transparent);
                        }
                    }

                    if (hasFixed)
                    {
                        doc.ClearSelection2(true);
                        if (comp.Select4(false, null, false))
                        {
                            if (fixedFlag) assyDoc.FixComponent();
                            else assyDoc.UnfixComponent();
                        }
                    }

                    doc.ClearSelection2(true);

                    var cInfo = new Dictionary<string, object>();
                    cInfo["component_name"] = comp.Name2;
                    cInfo["select_id"] = comp.GetSelectByIDString();
                    cInfo["path"] = compPath;
                    cInfo["initial_position_mm"] = new double[] { xMm, yMm, zMm };
                    cInfo["visible"] = comp.Visible == (int)swComponentVisibilityState_e.swComponentVisible;
                    cInfo["transparent"] = transparent;
                    cInfo["is_fixed"] = comp.IsFixed();
                    cInfo["bounds_mm"] = ReadComponentBoxMm(comp);
                    addedComponents.Add(cInfo);
                }
            }

            doc.ClearSelection2(true);
            assyDoc.EditRebuild();
            try { doc.ShowNamedView2("*Isometric", (int)swStandardViews_e.swIsometricView); } catch { }
            doc.ViewZoomtofit2();

            int totalComps = 0;
            try
            {
                object[] allComps = assyDoc.GetComponents(false) as object[];
                totalComps = allComps != null ? allComps.Length : 0;
            }
            catch { }

            var result = new Dictionary<string, object>();
            result["success"] = true;
            result["status"] = "Basarili";
            result["assembly_title"] = assyTitle;
            result["document_type"] = GetDocTypeName(doc.GetType());
            if (!string.IsNullOrEmpty(templateUsed))
            {
                result["template_used"] = templateUsed;
            }
            result["added_component_count"] = addedComponents.Count;
            result["total_component_count"] = totalComps;
            result["added_components"] = addedComponents;

            Logger.Info(string.Format("Assembly '{0}' ready: added={1}, total={2}",
                assyTitle, addedComponents.Count, totalComps));
            return result;
        }

        // 7d. Add concentric, coincident, distance, angle, or gear mate using AddMate5 / CreateMateData (CamFollower strictly blocked)
        public Dictionary<string, object> AddAssemblyMate(
            string mateType,
            object entity1Spec,
            object entity2Spec,
            string alignment,
            bool flip,
            double distanceMm,
            double angleDeg,
            bool lockRotation,
            double ratioNum,
            double ratioDen,
            bool replaceExisting,
            string mateName,
            string assemblyPath)
        {
            Logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "AddAssemblyMate called: type={0}, align={1}, flip={2}, distMm={3}, angleDeg={4}, ratio={5}:{6}, replace={7}",
                mateType, alignment, flip, distanceMm, angleDeg, ratioNum, ratioDen, replaceExisting));

            string normType = (mateType ?? "").Trim().ToLowerInvariant().Replace("-", "_");
            if (normType == "camfollower" || normType == "cam_follower" || normType == "cam")
            {
                throw new ArgumentException("CamFollower iliskisi kararsizligi nedeniyle yasaklanmistir. Desteklenenler: concentric, coincident, distance, angle, gear.");
            }

            int swMateType;
            switch (normType)
            {
                case "concentric":
                    swMateType = (int)swMateType_e.swMateCONCENTRIC;
                    break;
                case "coincident":
                    swMateType = (int)swMateType_e.swMateCOINCIDENT;
                    break;
                case "distance":
                    swMateType = (int)swMateType_e.swMateDISTANCE;
                    break;
                case "angle":
                    swMateType = (int)swMateType_e.swMateANGLE;
                    break;
                case "gear":
                    swMateType = (int)swMateType_e.swMateGEAR;
                    break;
                default:
                    throw new ArgumentException("Desteklenmeyen mate_type: '" + mateType + "'. Desteklenenler: concentric, coincident, distance, angle, gear.");
            }

            bool isGear = swMateType == (int)swMateType_e.swMateGEAR;
            if (isGear)
            {
                if (double.IsNaN(ratioNum) || double.IsInfinity(ratioNum) || ratioNum <= 0.0
                    || double.IsNaN(ratioDen) || double.IsInfinity(ratioDen) || ratioDen <= 0.0)
                {
                    throw new ArgumentException("gear iliskisi icin ratio_num ve ratio_den 0'dan buyuk sonlu sayilar olmalidir.");
                }
            }

            string normAlign = (alignment ?? "closest").Trim().ToLowerInvariant().Replace("-", "_");
            int swAlign;
            switch (normAlign)
            {
                case "aligned":
                    swAlign = (int)swMateAlign_e.swMateAlignALIGNED;
                    break;
                case "anti_aligned":
                case "antialigned":
                    swAlign = (int)swMateAlign_e.swMateAlignANTI_ALIGNED;
                    break;
                case "closest":
                case "":
                    swAlign = isGear
                        ? (int)swMateAlign_e.swMateAlignALIGNED
                        : (int)swMateAlign_e.swMateAlignCLOSEST;
                    normAlign = isGear ? "aligned" : "closest";
                    break;
                default:
                    throw new ArgumentException("Gecersiz alignment: '" + alignment + "'. Desteklenenler: aligned, anti_aligned, closest.");
            }

            if (entity1Spec == null || entity2Spec == null)
            {
                throw new ArgumentException("Mate olusturmak icin hem entity_1 hem entity_2 belirtilmelidir.");
            }

            string hudDetail = isGear
                ? string.Format(CultureInfo.InvariantCulture, "gear ({0:0.##}:{1:0.##}) ilişkisi bağlanıyor", ratioNum, ratioDen)
                : string.Format(CultureInfo.InvariantCulture, "{0} ilişkisi bağlanıyor", normType);
            CadHudOverlay.UpdateStatus(
                "ÇİZİYOR",
                "Montaj ilişkisi (Mate) tanımlanıyor...",
                hudDetail,
                60);

            ISldWorks app = GetConnectedApp(false, true);
            IModelDoc2 doc;
            IAssemblyDoc assyDoc;
            EnsureAssemblyDocument(app, assemblyPath, out doc, out assyDoc);

            if (replaceExisting && !string.IsNullOrWhiteSpace(mateName))
            {
                DeleteMateByName(doc, assyDoc, mateName.Trim());
            }

            doc.ClearSelection2(true);
            ISelectionMgr selMgr = (ISelectionMgr)doc.SelectionManager;

            string entity1Desc;
            string entity2Desc;
            IComponent2 comp1;
            IComponent2 comp2;

            if (!ResolveAndSelectMateEntity(app, doc, assyDoc, selMgr, entity1Spec, out entity1Desc, out comp1))
            {
                doc.ClearSelection2(true);
                throw new InvalidOperationException("Ilk mate ogesi (entity_1) secilemedi: " + entity1Desc);
            }

            if (!ResolveAndSelectMateEntity(app, doc, assyDoc, selMgr, entity2Spec, out entity2Desc, out comp2))
            {
                doc.ClearSelection2(true);
                throw new InvalidOperationException("Ikinci mate ogesi (entity_2) secilemedi: " + entity2Desc);
            }

            object selObj1 = null;
            object selObj2 = null;
            try
            {
                if (selMgr.GetSelectedObjectCount2(-1) >= 2)
                {
                    selObj1 = selMgr.GetSelectedObject6(1, -1);
                    selObj2 = selMgr.GetSelectedObject6(2, -1);
                }
            }
            catch { }

            Dictionary<string, object> boundsBefore = new Dictionary<string, object>();
            if (comp1 != null) boundsBefore[comp1.Name2] = ReadComponentBoxMm(comp1);
            if (comp2 != null && (comp1 == null || !string.Equals(comp1.Name2, comp2.Name2, StringComparison.OrdinalIgnoreCase)))
            {
                boundsBefore[comp2.Name2] = ReadComponentBoxMm(comp2);
            }

            double distM = MmToMeters(distanceMm);
            double angleRad = angleDeg * Math.PI / 180.0;
            double gearNum = isGear ? ratioNum : 1.0;
            double gearDen = isGear ? ratioDen : 1.0;
            int mateErrStatus = 0;

            IMate2 mate = assyDoc.AddMate5(
                swMateType,
                swAlign,
                flip,
                distM,
                distM,
                distM,
                gearNum,
                gearDen,
                angleRad,
                angleRad,
                angleRad,
                false,
                lockRotation,
                0,
                out mateErrStatus);

            IFeature mateFeat = mate as IFeature;
            if (isGear && ((mate == null && mateFeat == null) || (mateErrStatus != 0 && mateErrStatus != (int)swAddMateError_e.swAddMateError_NoError)))
            {
                Logger.Warn(string.Format(
                    CultureInfo.InvariantCulture,
                    "AddMate5(swMateGEAR) returned status={0}, mateNull={1}; trying CreateMateData(swMateGEAR) fallback.",
                    mateErrStatus, mate == null));
                int fallbackErr;
                IFeature fallbackFeat = CreateGearMateFallback(
                    doc, assyDoc, selObj1, selObj2, ratioNum, ratioDen, flip, out fallbackErr);
                if (fallbackFeat != null)
                {
                    mateFeat = fallbackFeat;
                    mate = fallbackFeat as IMate2;
                    mateErrStatus = fallbackErr;
                }
            }

            bool? actualGearReverse = null;
            double actualRatioNum = ratioNum;
            double actualRatioDen = ratioDen;
            if (isGear && mateFeat != null)
            {
                try
                {
                    IGearMateFeatureData gd = mateFeat.GetDefinition() as IGearMateFeatureData;
                    if (gd != null)
                    {
                        if (gd.Reverse != flip)
                        {
                            gd.Reverse = flip;
                            bool modOk = mateFeat.ModifyDefinition(gd, doc, null);
                            Logger.Info(string.Format("Updated IGearMateFeatureData.Reverse={0} (ModifyDefinition={1})", flip, modOk));
                            if (!modOk && selObj1 != null && selObj2 != null)
                            {
                                string tmpDelName = mateFeat.Name;
                                DeleteMateByName(doc, assyDoc, tmpDelName);
                                int fbErr;
                                IFeature fbFeat = CreateGearMateFallback(
                                    doc, assyDoc, selObj1, selObj2, ratioNum, ratioDen, flip, out fbErr);
                                if (fbFeat != null)
                                {
                                    mateFeat = fbFeat;
                                    mate = fbFeat as IMate2;
                                    mateErrStatus = fbErr;
                                }
                            }
                            gd = mateFeat != null ? mateFeat.GetDefinition() as IGearMateFeatureData : null;
                        }
                        if (gd != null)
                        {
                            actualGearReverse = gd.Reverse;
                            actualRatioNum = gd.GearRatioNumerator;
                            actualRatioDen = gd.GearRatioDenominator;
                        }
                    }
                }
                catch (Exception exGear)
                {
                    Logger.Warn("Inspect/adjust IGearMateFeatureData failed: " + exGear.Message);
                }
            }

            string createdMateName = "";
            if (mateFeat != null)
            {
                if (!string.IsNullOrWhiteSpace(mateName))
                {
                    try { mateFeat.Name = mateName.Trim(); } catch { }
                }
                createdMateName = mateFeat.Name;
            }

            doc.ClearSelection2(true);
            assyDoc.EditRebuild();
            doc.ForceRebuild3(false);
            doc.ViewZoomtofit2();

            Dictionary<string, object> boundsAfter = new Dictionary<string, object>();
            bool allBoundsValid = true;
            if (comp1 != null)
            {
                Dictionary<string, object> b1 = ReadComponentBoxMm(comp1);
                boundsAfter[comp1.Name2] = b1;
                if (!IsComponentBoxValid(b1)) allBoundsValid = false;
            }
            if (comp2 != null && (comp1 == null || !string.Equals(comp1.Name2, comp2.Name2, StringComparison.OrdinalIgnoreCase)))
            {
                Dictionary<string, object> b2 = ReadComponentBoxMm(comp2);
                boundsAfter[comp2.Name2] = b2;
                if (!IsComponentBoxValid(b2)) allBoundsValid = false;
            }

            bool mateCreated = (mate != null) || (mateFeat != null);
            bool mateOk = mateCreated && (mateErrStatus == (int)swAddMateError_e.swAddMateError_NoError || mateErrStatus == 0);
            var result = new Dictionary<string, object>();
            result["success"] = mateOk && allBoundsValid;
            result["status"] = (mateOk && allBoundsValid) ? "Basarili" : "Sorunlu";
            result["mate_name"] = createdMateName;
            result["mate_type"] = normType;
            result["alignment"] = normAlign;
            result["flip"] = flip;
            if (isGear)
            {
                result["ratio_num"] = actualRatioNum;
                result["ratio_den"] = actualRatioDen;
                if (actualGearReverse.HasValue)
                {
                    result["gear_reverse"] = actualGearReverse.Value;
                }
            }
            result["mate_status_detail"] = GetMateErrorName(mateErrStatus, mateCreated);
            result["entity_1_selected"] = entity1Desc;
            result["entity_2_selected"] = entity2Desc;
            result["bounds_valid"] = allBoundsValid;
            result["bounds_before_mm"] = boundsBefore;
            result["bounds_after_mm"] = boundsAfter;

            Logger.Info(string.Format("AddAssemblyMate '{0}' ({1}): ok={2}, detail={3}",
                createdMateName, normType, result["success"], result["mate_status_detail"]));
            return result;
        }

        // 7e. Check assembly interference natively (optional full-rotation sweep via named angle mate)
        public Dictionary<string, object> CheckAssemblyInterference(
            string driveMateName,
            double? angleStepDeg,
            bool treatCoincidenceAsInterference,
            bool ignoreHiddenBodies,
            string assemblyPath)
        {
            Logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "CheckAssemblyInterference called: driveMate={0}, stepDeg={1}, coincidence={2}, ignoreHidden={3}",
                driveMateName,
                angleStepDeg.HasValue ? angleStepDeg.Value.ToString(CultureInfo.InvariantCulture) : "none",
                treatCoincidenceAsInterference,
                ignoreHiddenBodies));

            bool doSweep = !string.IsNullOrWhiteSpace(driveMateName) && angleStepDeg.HasValue;
            if (doSweep && angleStepDeg.Value <= 0.0)
            {
                throw new ArgumentException("angle_step_deg 0'dan buyuk olmalidir.");
            }

            CadHudOverlay.UpdateStatus(
                "DOĞRULANIYOR",
                "360° kinematik girişim testi yapılıyor...",
                doSweep ? string.Format(CultureInfo.InvariantCulture, "{0} ({1}° adım) | Çakışma hacmi kontrol ediliyor", driveMateName.Trim(), angleStepDeg.Value) : "Çakışma hacmi kontrol ediliyor",
                80);

            ISldWorks app = GetConnectedApp(false, true);
            IModelDoc2 doc;
            IAssemblyDoc assyDoc;
            EnsureAssemblyDocument(app, assemblyPath, out doc, out assyDoc);

            assyDoc.EditRebuild();

            if (!doSweep)
            {
                double totalVolMm3;
                List<Dictionary<string, object>> pairs = RunSingleInterferenceCheck(
                    doc, assyDoc, treatCoincidenceAsInterference, ignoreHiddenBodies, out totalVolMm3);

                bool passed = pairs.Count == 0;
                var result = new Dictionary<string, object>();
                result["success"] = true;
                result["status"] = passed ? "Basarili" : "Sorunlu";
                result["passed"] = passed;
                result["interfering_pair_count"] = pairs.Count;
                result["total_overlap_volume_mm3"] = Math.Round(totalVolMm3, 4);
                result["pairs"] = pairs;
                return result;
            }

            IDimension driveDim = ReadMateDimension(doc, driveMateName.Trim());
            if (driveDim == null)
            {
                throw new InvalidOperationException("Aci taramasi icin mate boyutu bulunamadi: " + driveMateName);
            }

            double origRad = driveDim.SystemValue;
            double stepDeg = angleStepDeg.Value;
            var stepResults = new List<Dictionary<string, object>>();
            var worstPairs = new List<Dictionary<string, object>>();
            double worstStepVolMm3 = 0.0;
            double? worstAngleDeg = null;
            bool allStepsPassed = true;

            try
            {
                for (double deg = 0.0; deg < 360.0 - 1e-6; deg += stepDeg)
                {
                    double rad = deg * Math.PI / 180.0;
                    driveDim.SetSystemValue3(rad, (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null);
                    assyDoc.EditRebuild();

                    double stepVolMm3;
                    List<Dictionary<string, object>> stepPairs = RunSingleInterferenceCheck(
                        doc, assyDoc, treatCoincidenceAsInterference, ignoreHiddenBodies, out stepVolMm3);

                    if (stepPairs.Count > 0)
                    {
                        allStepsPassed = false;
                        if (stepVolMm3 > worstStepVolMm3 || !worstAngleDeg.HasValue)
                        {
                            worstStepVolMm3 = stepVolMm3;
                            worstAngleDeg = Math.Round(deg, 3);
                            worstPairs = stepPairs;
                        }
                    }

                    var sInfo = new Dictionary<string, object>();
                    sInfo["angle_deg"] = Math.Round(deg, 3);
                    sInfo["interfering_pair_count"] = stepPairs.Count;
                    sInfo["total_overlap_volume_mm3"] = Math.Round(stepVolMm3, 4);
                    sInfo["component_poses"] = ReadAssemblyComponentPoses(app, assyDoc);
                    if (stepPairs.Count > 0)
                    {
                        sInfo["pairs"] = stepPairs;
                    }
                    stepResults.Add(sInfo);
                }
            }
            finally
            {
                try
                {
                    driveDim.SetSystemValue3(origRad, (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null);
                    assyDoc.EditRebuild();
                    doc.ViewZoomtofit2();
                }
                catch { }
            }

            var sweepResult = new Dictionary<string, object>();
            sweepResult["success"] = true;
            sweepResult["status"] = allStepsPassed ? "Basarili" : "Sorunlu";
            sweepResult["passed"] = allStepsPassed;
            sweepResult["drive_mate_name"] = driveMateName.Trim();
            sweepResult["angle_step_deg"] = stepDeg;
            sweepResult["steps_evaluated"] = stepResults.Count;
            sweepResult["worst_angle_deg"] = worstAngleDeg;
            sweepResult["interfering_pair_count"] = worstPairs.Count;
            sweepResult["total_overlap_volume_mm3"] = Math.Round(worstStepVolMm3, 4);
            sweepResult["pairs"] = worstPairs;
            sweepResult["step_results"] = stepResults;
            return sweepResult;
        }

        // 7f. Animate an assembly mechanism in real-time in the 3D viewport (optionally exporting PNG frames)
        public Dictionary<string, object> AnimateMechanism(
            string driveMateName,
            double totalAngleDeg,
            double stepDeg,
            int frameDelayMs,
            string exportFramesDir,
            string assemblyPath)
        {
            Logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "AnimateMechanism called: driveMate={0}, totalAngleDeg={1}, stepDeg={2}, delayMs={3}, exportDir={4}",
                driveMateName, totalAngleDeg, stepDeg, frameDelayMs, exportFramesDir ?? ""));

            if (string.IsNullOrWhiteSpace(driveMateName))
            {
                throw new ArgumentException("Animasyon icin drive_mate_name belirtilmelidir (orn: 'DriveAngle').");
            }
            if (double.IsNaN(totalAngleDeg) || double.IsInfinity(totalAngleDeg) || Math.Abs(totalAngleDeg) < 1e-6)
            {
                throw new ArgumentException("total_angle_deg 0'dan farkli sonlu bir sayi olmalidir.");
            }
            if (double.IsNaN(stepDeg) || double.IsInfinity(stepDeg) || stepDeg <= 0.0)
            {
                throw new ArgumentException("step_deg 0'dan buyuk sonlu bir sayi olmalidir.");
            }
            if (frameDelayMs < 0) frameDelayMs = 0;

            string resolvedExportDir = null;
            if (!string.IsNullOrWhiteSpace(exportFramesDir))
            {
                string trimmedDir = exportFramesDir.Trim();
                resolvedExportDir = Path.IsPathRooted(trimmedDir)
                    ? Path.GetFullPath(trimmedDir)
                    : Path.GetFullPath(Path.Combine(_workspaceRoot, trimmedDir));
                if (!Directory.Exists(resolvedExportDir))
                {
                    Directory.CreateDirectory(resolvedExportDir);
                }
            }

            CadHudOverlay.UpdateStatus(
                "ÇİZİYOR",
                "Mekanizma animasyonu oynatılıyor...",
                string.Format(CultureInfo.InvariantCulture, "{0} | 0° / {1:0.#}°", driveMateName.Trim(), totalAngleDeg),
                1);

            ISldWorks app = GetConnectedApp(false, true);
            IModelDoc2 doc;
            IAssemblyDoc assyDoc;
            EnsureAssemblyDocument(app, assemblyPath, out doc, out assyDoc);

            IDimension driveDim = ReadMateDimension(doc, driveMateName.Trim());
            if (driveDim == null)
            {
                throw new InvalidOperationException("Animasyon icin mate boyutu bulunamadi: " + driveMateName);
            }

            double origRad = driveDim.SystemValue;
            double absTotal = Math.Abs(totalAngleDeg);
            double sign = totalAngleDeg >= 0.0 ? 1.0 : -1.0;
            int totalSteps = (int)Math.Ceiling(absTotal / stepDeg);
            int framesRendered = 0;
            int framesExported = 0;

            IModelView mv = null;
            bool prevSuppressCursor = false;
            try
            {
                mv = doc.ActiveView as IModelView;
                if (mv != null)
                {
                    prevSuppressCursor = mv.SuppressWaitCursorDuringRedraw;
                    mv.SuppressWaitCursorDuringRedraw = true;
                }
            }
            catch { }

            Stopwatch sw = Stopwatch.StartNew();
            try
            {
                for (int stepIdx = 1; stepIdx <= totalSteps; stepIdx++)
                {
                    double progressedDeg = Math.Min(stepIdx * stepDeg, absTotal);
                    double curDeg = progressedDeg * sign;
                    // SolidWorks MatePlanarAngleDim rejects values outside [0, 2*pi]; wrap continuously per step.
                    double rad = NormalizeRadians0To2Pi(origRad + curDeg * Math.PI / 180.0);

                    int setRc = driveDim.SetSystemValue3(rad, (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null);
                    if (setRc != 0)
                    {
                        Logger.Warn(string.Format(CultureInfo.InvariantCulture,
                            "AnimateMechanism SetSystemValue3 returned {0} at step {1} (curDeg={2:0.###}, wrappedDeg={3:0.###})",
                            setRc, stepIdx, curDeg, rad * 180.0 / Math.PI));
                    }
                    doc.EditRebuild3();

                    if (stepIdx <= 2 || (stepIdx >= 70 && stepIdx <= 75) || (stepIdx >= 143 && stepIdx <= 146) || stepIdx == totalSteps)
                    {
                        double actualDeg = driveDim.SystemValue * 180.0 / Math.PI;
                        Logger.Info(string.Format(CultureInfo.InvariantCulture,
                            "AnimateMechanism step {0}/{1}: target={2:0.##} deg (wrapped={3:0.##}, actual={4:0.##}, rc={5}) | {6}",
                            stepIdx, totalSteps, curDeg, rad * 180.0 / Math.PI, actualDeg, setRc,
                            FormatDynamicComponentAngles(app, assyDoc)));
                    }

                    if (mv != null)
                    {
                        mv.GraphicsRedraw(null);
                    }
                    else
                    {
                        doc.GraphicsRedraw2();
                    }

                    int pct = (int)Math.Max(1, Math.Min(100, Math.Round(100.0 * progressedDeg / absTotal)));
                    CadHudOverlay.UpdateStatus(
                        "ÇİZİYOR",
                        "Mekanizma animasyonu oynatılıyor...",
                        string.Format(CultureInfo.InvariantCulture, "{0} | {1:0.#}° / {2:0.#}°",
                            driveMateName.Trim(), curDeg, totalAngleDeg),
                        pct);

                    if (!string.IsNullOrEmpty(resolvedExportDir))
                    {
                        string framePath = Path.Combine(
                            resolvedExportDir,
                            string.Format(CultureInfo.InvariantCulture, "frame_{0:D4}.png", stepIdx));
                        int saveErr = 0;
                        int saveWarn = 0;
                        bool saved = doc.Extension.SaveAs3(
                            framePath,
                            (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                            (int)swSaveAsOptions_e.swSaveAsOptions_Silent,
                            null,
                            null,
                            ref saveErr,
                            ref saveWarn);
                        if (saved && File.Exists(framePath))
                        {
                            framesExported++;
                        }
                        else
                        {
                            Logger.Warn(string.Format("Frame export SaveAs3 failed at step {0}: err={1}, warn={2}", stepIdx, saveErr, saveWarn));
                        }
                    }

                    framesRendered++;
                    System.Windows.Forms.Application.DoEvents();
                    if (frameDelayMs > 0)
                    {
                        Thread.Sleep(frameDelayMs);
                    }
                }
            }
            finally
            {
                sw.Stop();
                try
                {
                    driveDim.SetSystemValue3(origRad, (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null);
                    doc.EditRebuild3();
                    if (mv != null)
                    {
                        mv.SuppressWaitCursorDuringRedraw = prevSuppressCursor;
                    }
                    doc.GraphicsRedraw2();
                }
                catch { }
            }

            var animResult = new Dictionary<string, object>();
            animResult["success"] = true;
            animResult["status"] = "Basarili";
            animResult["drive_mate_name"] = driveMateName.Trim();
            animResult["frames_rendered"] = framesRendered;
            animResult["total_angle_deg"] = totalAngleDeg;
            animResult["step_deg"] = stepDeg;
            animResult["frame_delay_ms"] = frameDelayMs;
            animResult["elapsed_ms"] = sw.ElapsedMilliseconds;
            animResult["exported_frames_dir"] = resolvedExportDir;
            if (!string.IsNullOrEmpty(resolvedExportDir))
            {
                animResult["frames_exported"] = framesExported;
            }
            return animResult;
        }

        // 7d. Set color/transparency appearance on selected features, solid bodies, or the entire Part
        public Dictionary<string, object> SetFeatureAppearance(
            List<string> featureNames,
            string targetScope = "features",
            List<string> bodyNames = null,
            string preset = null,
            double[] colorRgb = null,
            double? transparency = null,
            double? ambient = null,
            double? diffuse = null,
            double? specular = null,
            double? shininess = null,
            double? emission = null,
            bool removeAppearance = false,
            string documentPath = null,
            bool saveAfter = false)
        {
            Logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "SetFeatureAppearance called: scope={0}, preset={1}, remove={2}, features={3}",
                targetScope ?? "features",
                preset ?? "",
                removeAppearance,
                featureNames != null ? featureNames.Count : 0));

            CadHudOverlay.UpdateStatus(
                "ÇİZİYOR",
                "Parça/unsur görünüm ve şeffaflık ayarları uygulanıyor...",
                !string.IsNullOrWhiteSpace(preset) ? "Hazır stil: " + preset : "Özel malzeme/şeffaflık",
                45);

            string scope = string.IsNullOrWhiteSpace(targetScope)
                ? "features"
                : targetScope.Trim().ToLowerInvariant();
            if (scope != "features" && scope != "bodies" && scope != "part")
            {
                throw new ArgumentException("Gecersiz target_scope: '" + targetScope + "'. Beklenen: 'features', 'bodies' veya 'part'.");
            }

            bool effectiveRemove;
            string presetLabel;
            double[] matProps = ResolveAppearanceMaterialProperties(
                preset, colorRgb, transparency, ambient, diffuse, specular, shininess, emission,
                removeAppearance, out effectiveRemove, out presetLabel);

            ISldWorks app = GetConnectedApp(false, true);
            IModelDoc2 doc = ActivateDocumentIfSpecified(app, documentPath, (int)swDocumentTypes_e.swDocPART);
            if (doc == null)
            {
                throw new InvalidOperationException("Aktif bir SolidWorks belgesi yok.");
            }
            if (doc.GetType() != (int)swDocumentTypes_e.swDocPART)
            {
                throw new InvalidOperationException(
                    "set_feature_appearance yalnizca Parca (.SLDPRT) belgelerinde desteklenir; montaj bilesenleri icin create_assembly_and_add_components (transparent) kullanin.");
            }

            IPartDoc partDoc = doc as IPartDoc;
            if (partDoc == null)
            {
                throw new InvalidOperationException("Parca arayuzu (IPartDoc) alinamadi.");
            }

            var matchedTargets = new List<string>();
            var missingTargets = new List<string>();
            var zeroFaceTargets = new List<string>();
            var updatedFaceRefs = new HashSet<IFace2>();

            if (scope == "features")
            {
                ApplyAppearanceToFeatures(
                    doc, featureNames, matProps, effectiveRemove,
                    matchedTargets, missingTargets, zeroFaceTargets, updatedFaceRefs);
            }
            else if (scope == "bodies")
            {
                ApplyAppearanceToBodies(
                    partDoc, bodyNames, matProps, effectiveRemove,
                    matchedTargets, missingTargets, zeroFaceTargets, updatedFaceRefs);
            }
            else
            {
                if (effectiveRemove)
                {
                    try { doc.Extension.RemoveMaterialProperty((int)swInConfigurationOpts_e.swThisConfiguration, null); } catch { }
                    try { doc.Extension.RemoveMaterialProperty((int)swInConfigurationOpts_e.swAllConfiguration, null); } catch { }
                }
                else
                {
                    try { doc.Extension.SetMaterialPropertyValues(matProps, (int)swInConfigurationOpts_e.swThisConfiguration, null); } catch { }
                    try { partDoc.MaterialPropertyValues = matProps; } catch { }
                }
                matchedTargets.Add(doc.GetTitle() ?? "Part");
            }

            try
            {
                IModelView mv = doc.ActiveView as IModelView;
                if (mv != null)
                {
                    mv.GraphicsRedraw(null);
                }
                doc.GraphicsRedraw2();
            }
            catch { }

            string currentPath = "";
            try { currentPath = doc.GetPathName() ?? ""; } catch { }
            bool didSave = false;
            if (saveAfter)
            {
                if (string.IsNullOrWhiteSpace(currentPath))
                {
                    throw new InvalidOperationException(
                        "Belge henuz diske kaydedilmedigi icin save_after=true calistirilamadi. Once save_document ile kaydedin.");
                }
                int saveErr = 0;
                int saveWarn = 0;
                didSave = doc.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref saveErr, ref saveWarn);
                if (!didSave)
                {
                    throw new InvalidOperationException(string.Format(
                        CultureInfo.InvariantCulture,
                        "Gorunum uygulandi ancak belge kaydedilemedi: '{0}' (Errors={1}, Warnings={2})",
                        currentPath, saveErr, saveWarn));
                }
            }

            var result = new Dictionary<string, object>();
            result["success"] = true;
            result["status"] = "Basarili";
            result["document_title"] = doc.GetTitle();
            if (!string.IsNullOrEmpty(currentPath))
            {
                result["document_path"] = currentPath;
            }
            result["target_scope"] = scope;
            result["preset_used"] = presetLabel;
            result["remove_appearance"] = effectiveRemove;
            result["matched_targets"] = matchedTargets;
            result["matched_target_count"] = matchedTargets.Count;
            result["missing_targets"] = missingTargets;
            result["zero_face_targets"] = zeroFaceTargets;
            result["updated_face_count"] = updatedFaceRefs.Count;
            if (!effectiveRemove && matProps != null)
            {
                result["transparency"] = Math.Round(matProps[7], 4);
                result["material_property_values"] = matProps;
            }
            result["saved"] = didSave;

            Logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "SetFeatureAppearance complete: scope={0}, matched={1}, faces={2}, missing={3}, saved={4}",
                scope, matchedTargets.Count, updatedFaceRefs.Count, missingTargets.Count, didSave));
            return result;
        }

        private static double Clamp01(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return 0.0;
            if (value < 0.0) return 0.0;
            if (value > 1.0) return 1.0;
            return value;
        }

        private static double[] ResolveAppearanceMaterialProperties(
            string preset,
            double[] colorRgb,
            double? transparency,
            double? ambient,
            double? diffuse,
            double? specular,
            double? shininess,
            double? emission,
            bool removeAppearance,
            out bool effectiveRemove,
            out string presetLabel)
        {
            var presets = new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase)
            {
                { "clear_glass",     new double[] { 0.72, 0.90, 0.98, 0.45, 0.55, 0.95, 0.90, 0.78, 0.05 } },
                { "blue_glass",      new double[] { 0.62, 0.86, 0.96, 0.45, 0.60, 0.92, 0.88, 0.68, 0.05 } },
                { "glass",           new double[] { 0.62, 0.86, 0.96, 0.45, 0.60, 0.92, 0.88, 0.68, 0.05 } },
                { "dark_tint_glass", new double[] { 0.25, 0.35, 0.42, 0.40, 0.55, 0.90, 0.85, 0.52, 0.03 } },
                { "metallic_silver", new double[] { 0.80, 0.82, 0.85, 0.35, 0.70, 0.65, 0.55, 0.00, 0.00 } },
                { "matte_charcoal",  new double[] { 0.22, 0.24, 0.27, 0.30, 0.60, 0.35, 0.30, 0.00, 0.00 } },
                { "seat_upholstery", new double[] { 0.28, 0.30, 0.34, 0.30, 0.65, 0.25, 0.25, 0.00, 0.00 } },
                { "accent_cyan",     new double[] { 0.35, 0.75, 0.92, 0.40, 0.70, 0.80, 0.70, 0.00, 0.05 } },
                { "opaque_reset",    new double[] { 0.78, 0.80, 0.82, 0.50, 0.75, 0.30, 0.30, 0.00, 0.00 } }
            };

            string trimmedPreset = string.IsNullOrWhiteSpace(preset) ? "" : preset.Trim().ToLowerInvariant();
            effectiveRemove = removeAppearance || trimmedPreset == "reset" || trimmedPreset == "remove";
            if (effectiveRemove)
            {
                presetLabel = "reset";
                return null;
            }

            double[] baseMat;
            if (!string.IsNullOrEmpty(trimmedPreset))
            {
                double[] found;
                if (!presets.TryGetValue(trimmedPreset, out found))
                {
                    throw new ArgumentException(
                        "Bilinmeyen preset: '" + preset + "'. Gecerli presetler: clear_glass, blue_glass, glass, dark_tint_glass, metallic_silver, matte_charcoal, seat_upholstery, accent_cyan, opaque_reset, reset.");
                }
                baseMat = (double[])found.Clone();
                presetLabel = trimmedPreset;
            }
            else if (transparency.HasValue || colorRgb == null || colorRgb.Length == 0)
            {
                baseMat = (double[])presets["clear_glass"].Clone();
                presetLabel = "clear_glass";
            }
            else
            {
                baseMat = new double[] { 0.75, 0.78, 0.82, 0.40, 0.70, 0.50, 0.40, 0.00, 0.00 };
                presetLabel = "custom";
            }

            if (colorRgb != null && colorRgb.Length > 0)
            {
                if (colorRgb.Length < 3)
                {
                    throw new ArgumentException("color_rgb tam olarak 3 bilesen [R, G, B] icermelidir.");
                }
                double scale = (colorRgb[0] > 1.0 || colorRgb[1] > 1.0 || colorRgb[2] > 1.0) ? (1.0 / 255.0) : 1.0;
                baseMat[0] = Clamp01(colorRgb[0] * scale);
                baseMat[1] = Clamp01(colorRgb[1] * scale);
                baseMat[2] = Clamp01(colorRgb[2] * scale);
            }

            if (ambient.HasValue) baseMat[3] = Clamp01(ambient.Value);
            if (diffuse.HasValue) baseMat[4] = Clamp01(diffuse.Value);
            if (specular.HasValue) baseMat[5] = Clamp01(specular.Value);
            if (shininess.HasValue) baseMat[6] = Clamp01(shininess.Value);
            if (transparency.HasValue) baseMat[7] = Clamp01(transparency.Value);
            if (emission.HasValue) baseMat[8] = Clamp01(emission.Value);
            return baseMat;
        }

        private static bool ApplyMaterialToFace(IFace2 face, double[] matProps, bool removeAppearance)
        {
            if (face == null) return false;
            if (removeAppearance)
            {
                bool cleared = false;
                try { if (face.RemoveMaterialProperty2((int)swInConfigurationOpts_e.swThisConfiguration, null)) cleared = true; } catch { }
                try { if (face.RemoveMaterialProperty()) cleared = true; } catch { }
                return cleared;
            }

            bool applied = false;
            try
            {
                face.SetMaterialPropertyValues2(matProps, (int)swInConfigurationOpts_e.swThisConfiguration, null);
                applied = true;
            }
            catch { }
            try
            {
                face.MaterialPropertyValues = matProps;
                applied = true;
            }
            catch { }
            return applied;
        }

        private static void ApplyAppearanceToFeatures(
            IModelDoc2 doc,
            List<string> featureNames,
            double[] matProps,
            bool removeAppearance,
            List<string> matchedTargets,
            List<string> missingTargets,
            List<string> zeroFaceTargets,
            HashSet<IFace2> updatedFaceRefs)
        {
            if (featureNames == null || featureNames.Count == 0)
            {
                throw new ArgumentException("target_scope='features' iken en az bir unsur adi (feature_names) belirtilmelidir.");
            }

            var requestedOrder = new List<string>();
            var requestedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rawName in featureNames)
            {
                if (string.IsNullOrWhiteSpace(rawName)) continue;
                string trimmed = rawName.Trim();
                if (requestedSet.Add(trimmed))
                {
                    requestedOrder.Add(trimmed);
                }
            }
            if (requestedOrder.Count == 0)
            {
                throw new ArgumentException("feature_names listesinde gecerli bir unsur adi bulunamadi.");
            }

            var featureByName = new Dictionary<string, IFeature>(StringComparer.OrdinalIgnoreCase);
            IFeature feat = doc.FirstFeature() as IFeature;
            while (feat != null)
            {
                string fName = (feat.Name ?? "").Trim();
                if (!string.IsNullOrEmpty(fName) && requestedSet.Contains(fName) && !featureByName.ContainsKey(fName))
                {
                    featureByName[fName] = feat;
                }
                feat = feat.GetNextFeature() as IFeature;
            }

            foreach (string reqName in requestedOrder)
            {
                IFeature targetFeat;
                if (!featureByName.TryGetValue(reqName, out targetFeat))
                {
                    missingTargets.Add(reqName);
                    continue;
                }

                if (removeAppearance)
                {
                    try { targetFeat.RemoveMaterialProperty2((int)swInConfigurationOpts_e.swThisConfiguration, null); } catch { }
                    try { targetFeat.RemoveMaterialProperty(); } catch { }
                }
                else
                {
                    try { targetFeat.SetMaterialPropertyValues2(matProps, (int)swInConfigurationOpts_e.swThisConfiguration, null); } catch { }
                }

                int faceCountForFeature = 0;
                object[] faces = null;
                try { faces = targetFeat.GetFaces() as object[]; } catch { }
                if (faces != null)
                {
                    foreach (object fObj in faces)
                    {
                        IFace2 face = fObj as IFace2;
                        if (face != null && ApplyMaterialToFace(face, matProps, removeAppearance))
                        {
                            faceCountForFeature++;
                            updatedFaceRefs.Add(face);
                        }
                    }
                }

                matchedTargets.Add(targetFeat.Name);
                if (faceCountForFeature == 0)
                {
                    zeroFaceTargets.Add(targetFeat.Name);
                }
            }

            if (matchedTargets.Count == 0)
            {
                throw new ArgumentException(
                    "Belirtilen unsurlarin hicbiri unsur agacinda bulunamadi: " + string.Join(", ", missingTargets.ToArray()));
            }
        }

        private static void ApplyAppearanceToBodies(
            IPartDoc partDoc,
            List<string> bodyNames,
            double[] matProps,
            bool removeAppearance,
            List<string> matchedTargets,
            List<string> missingTargets,
            List<string> zeroFaceTargets,
            HashSet<IFace2> updatedFaceRefs)
        {
            object[] rawBodies = null;
            try { rawBodies = partDoc.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[]; } catch { }
            if (rawBodies == null || rawBodies.Length == 0)
            {
                throw new InvalidOperationException("Parca belgesinde gorunum uygulanacak kati govde bulunamadi.");
            }

            var filterSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var filterOrder = new List<string>();
            if (bodyNames != null)
            {
                foreach (string bName in bodyNames)
                {
                    if (string.IsNullOrWhiteSpace(bName)) continue;
                    string trimmed = bName.Trim();
                    if (filterSet.Add(trimmed)) filterOrder.Add(trimmed);
                }
            }

            var foundSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (object bObj in rawBodies)
            {
                IBody2 body = bObj as IBody2;
                if (body == null) continue;
                string name = (body.Name ?? "").Trim();
                if (filterSet.Count > 0 && !filterSet.Contains(name))
                {
                    continue;
                }
                if (!string.IsNullOrEmpty(name)) foundSet.Add(name);

                if (removeAppearance)
                {
                    try { body.RemoveMaterialProperty((int)swInConfigurationOpts_e.swThisConfiguration, null); } catch { }
                }
                else
                {
                    try { body.MaterialPropertyValues2 = matProps; } catch { }
                }

                int faceCountForBody = 0;
                object[] faces = null;
                try { faces = body.GetFaces() as object[]; } catch { }
                if (faces != null)
                {
                    foreach (object fObj in faces)
                    {
                        IFace2 face = fObj as IFace2;
                        if (face != null && ApplyMaterialToFace(face, matProps, removeAppearance))
                        {
                            faceCountForBody++;
                            updatedFaceRefs.Add(face);
                        }
                    }
                }

                matchedTargets.Add(string.IsNullOrEmpty(name) ? "SolidBody" : name);
                if (faceCountForBody == 0)
                {
                    zeroFaceTargets.Add(string.IsNullOrEmpty(name) ? "SolidBody" : name);
                }
            }

            foreach (string reqBody in filterOrder)
            {
                if (!foundSet.Contains(reqBody))
                {
                    missingTargets.Add(reqBody);
                }
            }

            if (matchedTargets.Count == 0)
            {
                throw new ArgumentException("Belirtilen kati govdeler bulunamadi: " + string.Join(", ", missingTargets.ToArray()));
            }
        }

        // 8. Create a 5-Module 3D Threaded Hex Bolt (Hex Head + Head Chamfer + Cylindrical Shaft + Tip Chamfer + 3D Helical Thread Cut)
        public Dictionary<string, object> CreateHexBolt(
            double nominalDiameterMm,
            double pitchMm,
            double threadLengthMm,
            double totalLengthMm,
            double headAcrossFlatsMm,
            bool includeHelicalThread)
        {
            Logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "CreateHexBolt called: M{0}x{1}, threadLen={2}mm, totalLen={3}mm, headAcrossFlats={4}mm, helicalThread={5}",
                nominalDiameterMm, pitchMm, threadLengthMm, totalLengthMm, headAcrossFlatsMm, includeHelicalThread));

            if (nominalDiameterMm <= 0) nominalDiameterMm = 6.0;
            if (pitchMm <= 0) pitchMm = 1.0;
            if (threadLengthMm <= 0) threadLengthMm = 50.0;
            if (totalLengthMm <= threadLengthMm) totalLengthMm = threadLengthMm + 5.0;
            if (headAcrossFlatsMm <= nominalDiameterMm)
            {
                // Standard M6 across-flats is 10 mm
                headAcrossFlatsMm = Math.Abs(nominalDiameterMm - 6.0) < 0.01 ? 10.0 : Math.Round(nominalDiameterMm * 1.65, 1);
            }

            double headHeightMm = totalLengthMm - threadLengthMm;

            CadHudOverlay.UpdateStatus(
                "ÇİZİYOR",
                "5 modüllü metrik cıvata modelleniyor...",
                string.Format(CultureInfo.InvariantCulture, "M{0:0.#}x{1:0.##} | Boy: {2:0.#} mm", nominalDiameterMm, pitchMm, totalLengthMm),
                50);

            ISldWorks app = GetConnectedApp(true, true);
            IModelDoc2 doc = (IModelDoc2)app.ActiveDoc;
            if (doc != null && doc.GetType() == (int)swDocumentTypes_e.swDocPART)
            {
                var existingGeo = GetSolidGeometrySummary(doc);
                int bodyCount = existingGeo.ContainsKey("solid_body_count") ? Convert.ToInt32(existingGeo["solid_body_count"]) : 0;
                if (bodyCount > 0)
                {
                    if (string.IsNullOrEmpty(doc.GetPathName()))
                    {
                        try { app.CloseDoc(doc.GetTitle()); } catch { }
                    }
                    CreatePartDocument(null);
                    doc = (IModelDoc2)app.ActiveDoc;
                }
            }
            if (doc == null || doc.GetType() != (int)swDocumentTypes_e.swDocPART)
            {
                CreatePartDocument(null);
                doc = (IModelDoc2)app.ActiveDoc;
            }

            if (doc.SketchManager.ActiveSketch != null)
            {
                doc.SketchManager.InsertSketch(true);
            }

            bool prevInputDimVal = false;
            try
            {
                prevInputDimVal = app.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate);
                app.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, false);
            }
            catch { }

            var createdModules = new List<Dictionary<string, object>>();

            try
            {
                string frontPlaneName, topPlaneName, rightPlaneName;
                IFeature frontPlane = FindReferencePlane(doc, "Front", out frontPlaneName);
                IFeature topPlane = FindReferencePlane(doc, "Top", out topPlaneName);
                IFeature rightPlane = FindReferencePlane(doc, "Right", out rightPlaneName);

                double shaftRadiusM = MmToMeters(nominalDiameterMm / 2.0);
                double shaftLengthM = MmToMeters(threadLengthMm);
                double headHeightM = MmToMeters(headHeightMm);
                double headInscribedRadiusM = MmToMeters(headAcrossFlatsMm / 2.0);
                double headCornerRadiusM = headInscribedRadiusM / Math.Cos(Math.PI / 6.0);
                double pitchM = MmToMeters(pitchMm);

                // =========================================================================
                // MODULE 1: Hex Bolt Head (Z = 0 to Z = -headHeightM)
                // =========================================================================
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, frontPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;
                doc.SketchManager.CreatePolygon(0.0, 0.0, 0.0, 0.0, headInscribedRadiusM, 0.0, 6, true);
                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skHead = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skHead.Select2(false, 0);

                IFeature featHead = doc.FeatureManager.FeatureExtrusion3(
                    true, false, true, // Reverse direction (-Z: from 0 to -headHeightM)
                    (int)swEndConditions_e.swEndCondBlind, 0,
                    headHeightM, 0.0,
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false,
                    true, false, true,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false);

                if (featHead == null)
                {
                    throw new InvalidOperationException("Modul 1 (Altigen Bas) olusturulamadi.");
                }
                try { featHead.Name = "Modul1_Altigen_Bas"; } catch { }
                createdModules.Add(new Dictionary<string, object>
                {
                    { "module", 1 },
                    { "name", featHead.Name },
                    { "type", featHead.GetTypeName2() },
                    { "description", string.Format(CultureInfo.InvariantCulture, "Altigen bas (s={0} mm, yukseklik={1} mm)", headAcrossFlatsMm, headHeightMm) }
                });

                // Detect whether the base sketch plane extruded along the X-axis or the Z-axis
                bool axisIsX = false;
                try
                {
                    var headGeo = GetSolidGeometrySummary(doc);
                    double sx = headGeo.ContainsKey("exact_size_x_mm") ? Convert.ToDouble(headGeo["exact_size_x_mm"]) : 0.0;
                    double sz = headGeo.ContainsKey("exact_size_z_mm") ? Convert.ToDouble(headGeo["exact_size_z_mm"]) : 0.0;
                    if (Math.Abs(sx - headHeightMm) < Math.Abs(sz - headHeightMm))
                    {
                        axisIsX = true;
                    }
                }
                catch { }
                Logger.Info("Detected bolt central axis: " + (axisIsX ? "X-Axis" : "Z-Axis"));

                double[] boltAxisDir3D = axisIsX
                    ? new double[] { 1.0, 0.0, 0.0 }
                    : new double[] { 0.0, 0.0, 1.0 };

                // Candidate planes that contain the bolt axis (try topPlane and rightPlane)
                IFeature[] candidatePlanes = new IFeature[] { topPlane, rightPlane, frontPlane };

                // =========================================================================
                // MODULE 2: Hex Head Top Chamfer (360-deg Revolve Cut at axial = -headHeightM)
                // =========================================================================
                IFeature featHeadChamfer = null;
                foreach (IFeature candPlane in candidatePlanes)
                {
                    if (candPlane == null) continue;
                    featHeadChamfer = CreateRevolvedCornerCutAxial(
                        app, doc, candPlane, boltAxisDir3D,
                        -headHeightM - 0.002, shaftLengthM + 0.002,
                        -headHeightM - 0.0001, headInscribedRadiusM * 0.92,
                        -headHeightM - 0.0001, headCornerRadiusM + 0.0005,
                        -headHeightM + Math.Min(headHeightM * 0.35, 0.0015), headCornerRadiusM + 0.0005);
                    if (featHeadChamfer != null) break;
                }

                if (featHeadChamfer != null)
                {
                    try { featHeadChamfer.Name = "Modul2_Bas_Pahi"; } catch { }
                    createdModules.Add(new Dictionary<string, object>
                    {
                        { "module", 2 },
                        { "name", featHeadChamfer.Name },
                        { "type", featHeadChamfer.GetTypeName2() },
                        { "description", "Altigen civata basi ust pahi (30 derece donel kesme)" }
                    });
                }

                // =========================================================================
                // MODULE 3: M6 Cylindrical Shaft (axial = 0 to +shaftLengthM)
                // =========================================================================
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, frontPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;
                doc.SketchManager.CreateCircleByRadius(0.0, 0.0, 0.0, shaftRadiusM);
                doc.SketchManager.AddToDB = false;
                doc.ClearSelection2(true);
                doc.SketchManager.InsertSketch(true);

                IFeature skShaft = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skShaft.Select2(false, 0);

                IFeature featShaft = doc.FeatureManager.FeatureExtrusion3(
                    true, false, false, // Forward direction (0 to +shaftLengthM)
                    (int)swEndConditions_e.swEndCondBlind, 0,
                    shaftLengthM, 0.0,
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false,
                    true, false, true, // Merge = true
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false);

                if (featShaft == null)
                {
                    throw new InvalidOperationException("Modul 3 (M6 Silindirik Saft) olusturulamadi.");
                }
                try { featShaft.Name = "Modul3_M6_Saft_50mm"; } catch { }
                createdModules.Add(new Dictionary<string, object>
                {
                    { "module", 3 },
                    { "name", featShaft.Name },
                    { "type", featShaft.GetTypeName2() },
                    { "description", string.Format(CultureInfo.InvariantCulture, "Silindirik saft (Cap={0} mm, Boy={1} mm)", nominalDiameterMm, threadLengthMm) }
                });

                // =========================================================================
                // MODULE 4: Bolt Tip Chamfer at axial = +shaftLengthM (45-deg Revolve Cut)
                // =========================================================================
                double tipChamferM = Math.Min(pitchM * 0.85, 0.001);
                IFeature featTipChamfer = null;
                foreach (IFeature candPlane in candidatePlanes)
                {
                    if (candPlane == null) continue;
                    featTipChamfer = CreateRevolvedCornerCutAxial(
                        app, doc, candPlane, boltAxisDir3D,
                        -headHeightM - 0.002, shaftLengthM + 0.002,
                        shaftLengthM + 0.00005, shaftRadiusM - tipChamferM,
                        shaftLengthM + 0.00005, shaftRadiusM + 0.0003,
                        shaftLengthM - tipChamferM, shaftRadiusM + 0.0003);
                    if (featTipChamfer != null) break;
                }

                if (featTipChamfer != null)
                {
                    try { featTipChamfer.Name = "Modul4_Uc_Pahi"; } catch { }
                    createdModules.Add(new Dictionary<string, object>
                    {
                        { "module", 4 },
                        { "name", featTipChamfer.Name },
                        { "type", featTipChamfer.GetTypeName2() },
                        { "description", "Civata ucu 45 derece konik pah" }
                    });
                }

                // =========================================================================
                // MODULE 5: 3D Helical Thread Cut along the 50 mm Shaft
                // =========================================================================
                if (includeHelicalThread)
                {
                    double volBeforeThread = 0.0;
                    try
                    {
                        var geoBefore = GetSolidGeometrySummary(doc);
                        if (geoBefore.ContainsKey("volume_mm3"))
                            volBeforeThread = Convert.ToDouble(geoBefore["volume_mm3"]);
                    }
                    catch { }

                    doc.ClearSelection2(true);
                    SelectReferencePlane(doc, frontPlane);
                    doc.SketchManager.InsertSketch(true);
                    doc.SketchManager.AddToDB = true;
                    doc.SketchManager.CreateCircleByRadius(0.0, 0.0, 0.0, shaftRadiusM);
                    doc.SketchManager.AddToDB = false;

                    // Create Helix along the 50 mm shaft
                    double revolutions = threadLengthMm / pitchMm;
                    doc.InsertHelix(
                        false, // Reversed (will be verified via volume removal)
                        true,  // Clockwise = true
                        false, // Tapered = false
                        false, // Outward = false
                        (int)swHelixDefinedBy_e.swHelixDefinedByHeightAndPitch,
                        shaftLengthM,
                        pitchM,
                        revolutions,
                        0.0,
                        0.0);

                    IFeature helixFeat = FindLastFeatureByType(doc, "Helix");
                    if (helixFeat == null)
                    {
                        throw new InvalidOperationException("Helis unsuru (Helix) olusturulamadi.");
                    }

                    // Create triangular V-thread cut profile at the helix start point (axial = 0, radial = +/-shaftRadius)
                    double cutDepthM = pitchM * 0.54;       // ISO standard thread root depth (~0.54 * P)
                    double halfWidthM = pitchM * 0.36;      // Axial half-width (< 0.5 * P to prevent self-intersection)
                    double rInner = shaftRadiusM - cutDepthM;
                    double rOuter = shaftRadiusM + (pitchM * 0.15);

                    IFeature sweepCutFeat = null;
                    IFeature[] threadPlanes = new IFeature[] { rightPlane, topPlane };
                    double[] signs = new double[] { 1.0, -1.0 };
                    bool[] revOptions = new bool[] { false, true };

                    foreach (IFeature candPlane in threadPlanes)
                    {
                        if (candPlane == null || sweepCutFeat != null) continue;
                        foreach (double sgn in signs)
                        {
                            if (sweepCutFeat != null) break;
                            IFeature tryCut = TryCreateThreadSweepCutAxial(
                                app, doc, candPlane, helixFeat, boltAxisDir3D,
                                0.0, sgn * rInner,
                                -halfWidthM, sgn * rOuter,
                                +halfWidthM, sgn * rOuter);

                            if (tryCut != null)
                            {
                                bool cutAlongShaft = false;
                                foreach (bool rev in revOptions)
                                {
                                    try
                                    {
                                        IHelixFeatureData hData = (IHelixFeatureData)helixFeat.GetDefinition();
                                        if (hData != null && hData.ReverseDirection != rev)
                                        {
                                            hData.ReverseDirection = rev;
                                            helixFeat.ModifyDefinition(hData, doc, null);
                                        }
                                    }
                                    catch { }

                                    doc.ForceRebuild3(false);
                                    var geoAfter = GetSolidGeometrySummary(doc);
                                    double volAfter = geoAfter.ContainsKey("volume_mm3") ? Convert.ToDouble(geoAfter["volume_mm3"]) : volBeforeThread;
                                    double removedMm3 = volBeforeThread - volAfter;
                                    Logger.Info(string.Format(
                                        CultureInfo.InvariantCulture,
                                        "Thread candidate (plane={0}, sgn={1}, rev={2}) -> removed={3:F2} mm^3",
                                        candPlane.Name, sgn, rev, removedMm3));

                                    if (removedMm3 > 40.0)
                                    {
                                        cutAlongShaft = true;
                                        sweepCutFeat = tryCut;
                                        break;
                                    }
                                }

                                if (!cutAlongShaft)
                                {
                                    try
                                    {
                                        doc.ClearSelection2(true);
                                        tryCut.Select2(false, 0);
                                        doc.Extension.DeleteSelection2((int)swDeleteSelectionOptions_e.swDelete_Absorbed);
                                        doc.ForceRebuild3(false);
                                    }
                                    catch { }
                                }
                            }
                        }
                    }

                    if (sweepCutFeat != null)
                    {
                        try { sweepCutFeat.Name = "Modul5_M6_Helisel_Dis_50mm"; } catch { }
                        createdModules.Add(new Dictionary<string, object>
                        {
                            { "module", 5 },
                            { "name", sweepCutFeat.Name },
                            { "type", sweepCutFeat.GetTypeName2() },
                            { "helix_feature", helixFeat.Name },
                            { "description", string.Format(CultureInfo.InvariantCulture, "3B Helisel Vida Disi (M{0}x{1}, Dis Boyu={2} mm, {3} sarim)", nominalDiameterMm, pitchMm, threadLengthMm, revolutions) }
                        });
                    }
                    else
                    {
                        try { helixFeat.Name = "Modul5_M6_Helis_50mm"; } catch { }
                        createdModules.Add(new Dictionary<string, object>
                        {
                            { "module", 5 },
                            { "name", helixFeat.Name },
                            { "type", helixFeat.GetTypeName2() },
                            { "description", string.Format(CultureInfo.InvariantCulture, "3B Helisel Vida Yolu (M{0}x{1}, Dis Boyu={2} mm, {3} sarim)", nominalDiameterMm, pitchMm, threadLengthMm, revolutions) }
                        });
                    }
                }
            }
            finally
            {
                try
                {
                    app.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, prevInputDimVal);
                }
                catch { }
            }

            doc.ClearSelection2(true);
            doc.ForceRebuild3(false);
            doc.ViewZoomtofit2();

            var result = new Dictionary<string, object>();
            result["success"] = true;
            result["document_title"] = doc.GetTitle();
            result["bolt_specification"] = string.Format(CultureInfo.InvariantCulture, "M{0}x{1}", nominalDiameterMm, pitchMm);
            result["thread_length_mm"] = threadLengthMm;
            result["head_height_mm"] = headHeightMm;
            result["total_length_mm"] = totalLengthMm;
            result["head_across_flats_mm"] = headAcrossFlatsMm;
            result["module_count"] = createdModules.Count;
            result["modules"] = createdModules;
            result["geometry_summary"] = GetSolidGeometrySummary(doc);

            return result;
        }

        // 9. Create a 5-Module 3D Protein Shaker Cup Body (Body + Neck + Base Taper Chamfer + Hollow Liquid/Powder Cavity + 3D Helical Lid Threads)
        public Dictionary<string, object> CreateProteinShaker(
            double bodyOuterDiameterMm,
            double bodyHeightMm,
            double neckOuterDiameterMm,
            double neckHeightMm,
            double innerCavityDiameterMm,
            double bottomFloorThicknessMm,
            double threadPitchMm,
            double threadHeightMm)
        {
            Logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "CreateProteinShaker called: bodyOD={0}mm, bodyH={1}mm, neckOD={2}mm, neckH={3}mm, innerID={4}mm, pitch={5}mm, threadH={6}mm",
                bodyOuterDiameterMm, bodyHeightMm, neckOuterDiameterMm, neckHeightMm, innerCavityDiameterMm, threadPitchMm, threadHeightMm));

            if (bodyOuterDiameterMm <= 0) bodyOuterDiameterMm = 88.0;
            if (bodyHeightMm <= 0) bodyHeightMm = 160.0;
            if (neckOuterDiameterMm <= 0) neckOuterDiameterMm = 80.0;
            if (neckHeightMm <= 0) neckHeightMm = 22.0;
            if (innerCavityDiameterMm <= 0) innerCavityDiameterMm = 70.0;
            if (bottomFloorThicknessMm <= 0) bottomFloorThicknessMm = 6.0;
            if (threadPitchMm <= 0) threadPitchMm = 4.0;
            if (threadHeightMm <= 0) threadHeightMm = 16.0;

            ISldWorks app = GetConnectedApp(true, true);
            IModelDoc2 doc = (IModelDoc2)app.ActiveDoc;
            if (doc != null && doc.GetType() == (int)swDocumentTypes_e.swDocPART)
            {
                var existingGeo = GetSolidGeometrySummary(doc);
                int bodyCount = existingGeo.ContainsKey("solid_body_count") ? Convert.ToInt32(existingGeo["solid_body_count"]) : 0;
                if (bodyCount > 0)
                {
                    if (string.IsNullOrEmpty(doc.GetPathName()))
                    {
                        try { app.CloseDoc(doc.GetTitle()); } catch { }
                    }
                    CreatePartDocument(null);
                    doc = (IModelDoc2)app.ActiveDoc;
                }
            }
            if (doc == null || doc.GetType() != (int)swDocumentTypes_e.swDocPART)
            {
                CreatePartDocument(null);
                doc = (IModelDoc2)app.ActiveDoc;
            }

            if (doc.SketchManager.ActiveSketch != null)
            {
                doc.SketchManager.InsertSketch(true);
            }

            bool prevInputDimVal = false;
            try
            {
                prevInputDimVal = app.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate);
                app.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, false);
            }
            catch { }

            var createdModules = new List<Dictionary<string, object>>();

            try
            {
                string frontPlaneName, topPlaneName, rightPlaneName;
                IFeature frontPlane = FindReferencePlane(doc, "Front", out frontPlaneName);
                IFeature topPlane = FindReferencePlane(doc, "Top", out topPlaneName);
                IFeature rightPlane = FindReferencePlane(doc, "Right", out rightPlaneName);

                double bodyRadiusM = MmToMeters(bodyOuterDiameterMm / 2.0);
                double bodyHeightM = MmToMeters(bodyHeightMm);
                double neckRadiusM = MmToMeters(neckOuterDiameterMm / 2.0);
                double neckHeightM = MmToMeters(neckHeightMm);
                double innerRadiusM = MmToMeters(innerCavityDiameterMm / 2.0);
                double cavityDepthDownM = MmToMeters(bodyHeightMm - bottomFloorThicknessMm);
                double pitchM = MmToMeters(threadPitchMm);
                double threadHeightM = MmToMeters(threadHeightMm);

                // =========================================================================
                // MODULE 1: Shaker Main Cup Body (axial = 0 down to -bodyHeightM)
                // =========================================================================
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, frontPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;
                doc.SketchManager.CreateCircleByRadius(0.0, 0.0, 0.0, bodyRadiusM);
                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skBody = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skBody.Select2(false, 0);

                IFeature featBody = doc.FeatureManager.FeatureExtrusion3(
                    true, false, true, // Reverse direction (-X: from 0 down to -bodyHeightM)
                    (int)swEndConditions_e.swEndCondBlind, 0,
                    bodyHeightM, 0.0,
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false,
                    true, false, true,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false);

                if (featBody == null)
                {
                    throw new InvalidOperationException("Modul 1 (Shaker Ana Govde) olusturulamadi.");
                }
                try { featBody.Name = "Modul1_Shaker_Ana_Govde"; } catch { }
                createdModules.Add(new Dictionary<string, object>
                {
                    { "module", 1 },
                    { "name", featBody.Name },
                    { "type", featBody.GetTypeName2() },
                    { "description", string.Format(CultureInfo.InvariantCulture, "Shaker ana govdesi (Dis Cap={0} mm, Yukseklik={1} mm)", bodyOuterDiameterMm, bodyHeightMm) }
                });

                // Detect central axis direction (X-Axis vs Z-Axis)
                bool axisIsX = false;
                try
                {
                    var bodyGeo = GetSolidGeometrySummary(doc);
                    double sx = bodyGeo.ContainsKey("exact_size_x_mm") ? Convert.ToDouble(bodyGeo["exact_size_x_mm"]) : 0.0;
                    double sz = bodyGeo.ContainsKey("exact_size_z_mm") ? Convert.ToDouble(bodyGeo["exact_size_z_mm"]) : 0.0;
                    if (Math.Abs(sx - bodyHeightMm) < Math.Abs(sz - bodyHeightMm))
                    {
                        axisIsX = true;
                    }
                }
                catch { }
                Logger.Info("Detected shaker central axis: " + (axisIsX ? "X-Axis" : "Z-Axis"));

                double[] shakerAxisDir3D = axisIsX
                    ? new double[] { 1.0, 0.0, 0.0 }
                    : new double[] { 0.0, 0.0, 1.0 };

                // =========================================================================
                // MODULE 2: Shaker Top Neck Rim (axial = 0 up to +neckHeightM)
                // =========================================================================
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, frontPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;
                doc.SketchManager.CreateCircleByRadius(0.0, 0.0, 0.0, neckRadiusM);
                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skNeck = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skNeck.Select2(false, 0);

                IFeature featNeck = doc.FeatureManager.FeatureExtrusion3(
                    true, false, false, // Forward direction (+X: from 0 up to +neckHeightM)
                    (int)swEndConditions_e.swEndCondBlind, 0,
                    neckHeightM, 0.0,
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false,
                    true, false, true, // Merge = true
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false);

                if (featNeck == null)
                {
                    throw new InvalidOperationException("Modul 2 (Shaker Ust Agiz Bogazi) olusturulamadi.");
                }
                try { featNeck.Name = "Modul2_Kapak_Agiz_Bogazi"; } catch { }
                createdModules.Add(new Dictionary<string, object>
                {
                    { "module", 2 },
                    { "name", featNeck.Name },
                    { "type", featNeck.GetTypeName2() },
                    { "description", string.Format(CultureInfo.InvariantCulture, "Shaker ust vida bogazi (Dis Cap={0} mm, Yukseklik={1} mm)", neckOuterDiameterMm, neckHeightMm) }
                });

                // =========================================================================
                // MODULE 3: Ergonomic Cup-Holder Base Taper & Shoulder Chamfer (Revolve Cut)
                // =========================================================================
                IFeature[] candidatePlanes = new IFeature[] { topPlane, rightPlane };
                IFeature featBaseTaper = null;
                foreach (IFeature candPlane in candidatePlanes)
                {
                    if (candPlane == null) continue;
                    featBaseTaper = CreateRevolvedCornerCutAxial(
                        app, doc, candPlane, shakerAxisDir3D,
                        -bodyHeightM - 0.005, neckHeightM + 0.005,
                        -bodyHeightM - 0.0001, bodyRadiusM - 0.006,
                        -bodyHeightM - 0.0001, bodyRadiusM + 0.001,
                        -bodyHeightM + 0.018, bodyRadiusM + 0.001);
                    if (featBaseTaper != null) break;
                }

                if (featBaseTaper != null)
                {
                    try { featBaseTaper.Name = "Modul3_Taban_Konik_Pah"; } catch { }
                    createdModules.Add(new Dictionary<string, object>
                    {
                        { "module", 3 },
                        { "name", featBaseTaper.Name },
                        { "type", featBaseTaper.GetTypeName2() },
                        { "description", "Ergonomik alt taban konik daralma pahi (360 derece donel kesme)" }
                    });
                }

                // =========================================================================
                // MODULE 4: Hollow Interior Cavity for Water & Protein Powder
                // =========================================================================
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, frontPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;
                doc.SketchManager.CreateCircleByRadius(0.0, 0.0, 0.0, innerRadiusM);
                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skCavity = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skCavity.Select2(false, 0);

                // Dual-direction cut from X = 0:
                // - Cuts +154 mm in +X (completely opening the +22 mm top mouth)
                // - Cuts -154 mm in -X (hollowing the cup down to X = -154 mm, leaving a 6 mm solid bottom floor)
                IFeature featCavity = doc.FeatureManager.FeatureCut4(
                    false, // Sd = false (both directions from frontPlane)
                    false, // Flip
                    false, // Dir
                    (int)swEndConditions_e.swEndCondBlind,
                    (int)swEndConditions_e.swEndCondBlind,
                    cavityDepthDownM,
                    cavityDepthDownM,
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false, false,
                    false, true, false, false, false,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false, false);

                if (featCavity == null)
                {
                    throw new InvalidOperationException("Modul 4 (Su ve Toz Ic Haznesi) olusturulamadi.");
                }
                try { featCavity.Name = "Modul4_Su_ve_Toz_Ic_Haznesi"; } catch { }
                double capacityMl = Math.Round((Math.PI * Math.Pow(innerCavityDiameterMm / 2.0, 2.0) * (bodyHeightMm - bottomFloorThicknessMm + neckHeightMm)) / 1000.0, 1);
                createdModules.Add(new Dictionary<string, object>
                {
                    { "module", 4 },
                    { "name", featCavity.Name },
                    { "type", featCavity.GetTypeName2() },
                    { "capacity_ml", capacityMl },
                    { "description", string.Format(CultureInfo.InvariantCulture, "Su ve protein tozu ic haznesi (Ic Cap={0} mm, Derinlik={1} mm, Kapasite=~{2} ml)", innerCavityDiameterMm, (bodyHeightMm - bottomFloorThicknessMm + neckHeightMm), capacityMl) }
                });

                // =========================================================================
                // MODULE 5: 3D Helical Screw Threads on the Top Neck for the Shaker Lid
                // =========================================================================
                double volBeforeThread = 0.0;
                try
                {
                    var geoBefore = GetSolidGeometrySummary(doc);
                    if (geoBefore.ContainsKey("volume_mm3"))
                        volBeforeThread = Convert.ToDouble(geoBefore["volume_mm3"]);
                }
                catch { }

                doc.ClearSelection2(true);
                SelectReferencePlane(doc, frontPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;
                doc.SketchManager.CreateCircleByRadius(0.0, 0.0, 0.0, neckRadiusM);
                doc.SketchManager.AddToDB = false;

                double revolutions = threadHeightMm / threadPitchMm;
                doc.InsertHelix(
                    false, // Reversed = false (+X along the top neck)
                    true,  // Clockwise = true
                    false, // Tapered = false
                    false, // Outward = false
                    (int)swHelixDefinedBy_e.swHelixDefinedByHeightAndPitch,
                    threadHeightM,
                    pitchM,
                    revolutions,
                    0.0,
                    0.0);

                IFeature helixFeat = FindLastFeatureByType(doc, "Helix");
                if (helixFeat == null)
                {
                    throw new InvalidOperationException("Shaker kapak vida helisi (Helix) olusturulamadi.");
                }

                // Thread profile placed slightly above X = 0 (+0.4 mm to +2.4 mm) so it never touches the X = 0 shoulder
                double threadDepthM = 0.0015; // 1.5 mm deep coarse lid thread
                double rInnerThread = neckRadiusM - threadDepthM;
                double rOuterThread = neckRadiusM + 0.0005;

                IFeature sweepCutFeat = null;
                IFeature[] threadPlanes = new IFeature[] { rightPlane, topPlane };
                double[] signs = new double[] { 1.0, -1.0 };

                foreach (IFeature candPlane in threadPlanes)
                {
                    if (candPlane == null || sweepCutFeat != null) continue;
                    foreach (double sgn in signs)
                    {
                        if (sweepCutFeat != null) break;
                        IFeature tryCut = TryCreateThreadSweepCutAxial(
                            app, doc, candPlane, helixFeat, shakerAxisDir3D,
                            0.0014, sgn * rInnerThread,
                            0.0004, sgn * rOuterThread,
                            0.0024, sgn * rOuterThread);

                        if (tryCut != null)
                        {
                            doc.ForceRebuild3(false);
                            var geoAfter = GetSolidGeometrySummary(doc);
                            double volAfter = geoAfter.ContainsKey("volume_mm3") ? Convert.ToDouble(geoAfter["volume_mm3"]) : volBeforeThread;
                            double removedMm3 = volBeforeThread - volAfter;
                            Logger.Info(string.Format(
                                CultureInfo.InvariantCulture,
                                "Shaker thread candidate (plane={0}, sgn={1}) -> removed={2:F2} mm^3",
                                candPlane.Name, sgn, removedMm3));

                            if (removedMm3 > 100.0)
                            {
                                sweepCutFeat = tryCut;
                                break;
                            }
                            else
                            {
                                try
                                {
                                    doc.ClearSelection2(true);
                                    tryCut.Select2(false, 0);
                                    doc.Extension.DeleteSelection2((int)swDeleteSelectionOptions_e.swDelete_Absorbed);
                                    doc.ForceRebuild3(false);
                                }
                                catch { }
                            }
                        }
                    }
                }

                if (sweepCutFeat != null)
                {
                    try { sweepCutFeat.Name = "Modul5_Kapak_Vida_Disleri"; } catch { }
                    createdModules.Add(new Dictionary<string, object>
                    {
                        { "module", 5 },
                        { "name", sweepCutFeat.Name },
                        { "type", sweepCutFeat.GetTypeName2() },
                        { "helix_feature", helixFeat.Name },
                        { "description", string.Format(CultureInfo.InvariantCulture, "Shaker kapak agzi 3B helisel vida disleri (Cap={0} mm, Adim={1} mm, Yukseklik={2} mm, {3} sarim)", neckOuterDiameterMm, threadPitchMm, threadHeightMm, revolutions) }
                    });
                }
            }
            finally
            {
                try
                {
                    app.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, prevInputDimVal);
                }
                catch { }
            }

            doc.ClearSelection2(true);
            doc.ForceRebuild3(false);
            try { doc.ShowNamedView2("*İzometrik", (int)swStandardViews_e.swIsometricView); } catch { }
            doc.ViewZoomtofit2();

            var shakerResult = new Dictionary<string, object>();
            shakerResult["success"] = true;
            shakerResult["document_title"] = doc.GetTitle();
            shakerResult["total_height_mm"] = bodyHeightMm + neckHeightMm;
            shakerResult["body_outer_diameter_mm"] = bodyOuterDiameterMm;
            shakerResult["neck_outer_diameter_mm"] = neckOuterDiameterMm;
            shakerResult["inner_cavity_diameter_mm"] = innerCavityDiameterMm;
            shakerResult["module_count"] = createdModules.Count;
            shakerResult["modules"] = createdModules;
            shakerResult["geometry_summary"] = GetSolidGeometrySummary(doc);

            return shakerResult;
        }

        // 10. Create a 5-Module 3D M6 Hex Nut (Hex Body + Top/Bottom 30-deg Washer Face Chamfer + Tap Bore Hole + Inner Countersink Chamfer + 3D Internal Helical Female Thread Cut)
        public Dictionary<string, object> CreateHexNut(
            double nominalDiameterMm,
            double pitchMm,
            double nutHeightMm,
            double acrossFlatsMm,
            bool includeHelicalThread)
        {
            Logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "CreateHexNut called: M{0}x{1}, height={2}mm, acrossFlats={3}mm, helicalThread={4}",
                nominalDiameterMm, pitchMm, nutHeightMm, acrossFlatsMm, includeHelicalThread));

            if (nominalDiameterMm <= 0) nominalDiameterMm = 6.0;
            if (pitchMm <= 0) pitchMm = 1.0;
            if (nutHeightMm <= 0) nutHeightMm = 5.0; // ISO 4032 M6 standard thickness
            if (acrossFlatsMm <= nominalDiameterMm)
            {
                acrossFlatsMm = Math.Abs(nominalDiameterMm - 6.0) < 0.01 ? 10.0 : Math.Round(nominalDiameterMm * 1.65, 1);
            }

            ISldWorks app = GetConnectedApp(true, true);
            IModelDoc2 doc = (IModelDoc2)app.ActiveDoc;
            if (doc != null && doc.GetType() == (int)swDocumentTypes_e.swDocPART)
            {
                var existingGeo = GetSolidGeometrySummary(doc);
                int bodyCount = existingGeo.ContainsKey("solid_body_count") ? Convert.ToInt32(existingGeo["solid_body_count"]) : 0;
                if (bodyCount > 0)
                {
                    if (string.IsNullOrEmpty(doc.GetPathName()))
                    {
                        try { app.CloseDoc(doc.GetTitle()); } catch { }
                    }
                    CreatePartDocument(null);
                    doc = (IModelDoc2)app.ActiveDoc;
                }
            }
            if (doc == null || doc.GetType() != (int)swDocumentTypes_e.swDocPART)
            {
                CreatePartDocument(null);
                doc = (IModelDoc2)app.ActiveDoc;
            }

            if (doc.SketchManager.ActiveSketch != null)
            {
                doc.SketchManager.InsertSketch(true);
            }

            bool prevInputDimVal = false;
            try
            {
                prevInputDimVal = app.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate);
                app.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, false);
            }
            catch { }

            var createdModules = new List<Dictionary<string, object>>();

            try
            {
                string frontPlaneName, topPlaneName, rightPlaneName;
                IFeature frontPlane = FindReferencePlane(doc, "Front", out frontPlaneName);
                IFeature topPlane = FindReferencePlane(doc, "Top", out topPlaneName);
                IFeature rightPlane = FindReferencePlane(doc, "Right", out rightPlaneName);

                // ISO metric minor (tap drill) diameter: D_minor = D - 1.0 * P (for M6x1 -> 5.0 mm bore)
                double minorDiameterMm = Math.Round(nominalDiameterMm - pitchMm, 2);
                double boreRadiusM = MmToMeters(minorDiameterMm / 2.0);
                double majorRadiusM = MmToMeters(nominalDiameterMm / 2.0);
                double nutHeightM = MmToMeters(nutHeightMm);
                double inscribedRadiusM = MmToMeters(acrossFlatsMm / 2.0);
                double cornerRadiusM = inscribedRadiusM / Math.Cos(Math.PI / 6.0);
                double pitchM = MmToMeters(pitchMm);

                // =========================================================================
                // MODULE 1: Hexagonal Nut Body (axial = 0 to +nutHeightM)
                // =========================================================================
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, frontPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;
                doc.SketchManager.CreatePolygon(0.0, 0.0, 0.0, 0.0, inscribedRadiusM, 0.0, 6, true);
                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skHex = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skHex.Select2(false, 0);

                IFeature featHex = doc.FeatureManager.FeatureExtrusion3(
                    true, false, false, // Forward direction (+X: from 0 to +nutHeightM)
                    (int)swEndConditions_e.swEndCondBlind, 0,
                    nutHeightM, 0.0,
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false,
                    true, false, true,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false);

                if (featHex == null)
                {
                    throw new InvalidOperationException("Modul 1 (M6 Altigen Somun Govdesi) olusturulamadi.");
                }
                try { featHex.Name = "Modul1_M6_Altigen_Govde"; } catch { }
                createdModules.Add(new Dictionary<string, object>
                {
                    { "module", 1 },
                    { "name", featHex.Name },
                    { "type", featHex.GetTypeName2() },
                    { "description", string.Format(CultureInfo.InvariantCulture, "ISO 4032 M{0} altigen somun govdesi (s={1} mm, kalinlik={2} mm)", nominalDiameterMm, acrossFlatsMm, nutHeightMm) }
                });

                // Detect central axis direction (X-Axis vs Z-Axis)
                bool axisIsX = false;
                try
                {
                    var hexGeo = GetSolidGeometrySummary(doc);
                    double sx = hexGeo.ContainsKey("exact_size_x_mm") ? Convert.ToDouble(hexGeo["exact_size_x_mm"]) : 0.0;
                    double sz = hexGeo.ContainsKey("exact_size_z_mm") ? Convert.ToDouble(hexGeo["exact_size_z_mm"]) : 0.0;
                    if (Math.Abs(sx - nutHeightMm) < Math.Abs(sz - nutHeightMm))
                    {
                        axisIsX = true;
                    }
                }
                catch { }
                Logger.Info("Detected nut central axis: " + (axisIsX ? "X-Axis" : "Z-Axis"));

                double[] nutAxisDir3D = axisIsX
                    ? new double[] { 1.0, 0.0, 0.0 }
                    : new double[] { 0.0, 0.0, 1.0 };

                IFeature[] candidatePlanes = new IFeature[] { topPlane, rightPlane };

                // =========================================================================
                // MODULE 2: Outer 30-Deg Washer-Face Corner Chamfer at Top Face (axial = +nutHeightM)
                // =========================================================================
                IFeature featOuterChamfer = null;
                foreach (IFeature candPlane in candidatePlanes)
                {
                    if (candPlane == null) continue;
                    featOuterChamfer = CreateRevolvedCornerCutAxial(
                        app, doc, candPlane, nutAxisDir3D,
                        -0.002, nutHeightM + 0.002,
                        nutHeightM + 0.0001, inscribedRadiusM * 0.92,
                        nutHeightM + 0.0001, cornerRadiusM + 0.0005,
                        nutHeightM - Math.Min(nutHeightM * 0.28, 0.0014), cornerRadiusM + 0.0005);
                    if (featOuterChamfer != null) break;
                }

                if (featOuterChamfer != null)
                {
                    try { featOuterChamfer.Name = "Modul2_Somun_Dis_Pahi"; } catch { }
                    createdModules.Add(new Dictionary<string, object>
                    {
                        { "module", 2 },
                        { "name", featOuterChamfer.Name },
                        { "type", featOuterChamfer.GetTypeName2() },
                        { "description", "Altigen somun dis kose pahi (30 derece donel kesme)" }
                    });
                }

                // =========================================================================
                // MODULE 3: Central M6 Tap Drill Bore Hole (Diameter = 5.0 mm through all)
                // =========================================================================
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, frontPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;
                doc.SketchManager.CreateCircleByRadius(0.0, 0.0, 0.0, boreRadiusM);
                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skBore = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skBore.Select2(false, 0);

                IFeature featBore = doc.FeatureManager.FeatureCut4(
                    false, // Sd = false (both directions through the nut)
                    false,
                    false,
                    (int)swEndConditions_e.swEndCondBlind,
                    (int)swEndConditions_e.swEndCondBlind,
                    nutHeightM * 2.0,
                    nutHeightM * 2.0,
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false, false,
                    false, true, false, false, false,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false, false);

                if (featBore == null)
                {
                    throw new InvalidOperationException("Modul 3 (M6 Merkez Delik) olusturulamadi.");
                }
                try { featBore.Name = "Modul3_M6_Merkez_Delik"; } catch { }
                createdModules.Add(new Dictionary<string, object>
                {
                    { "module", 3 },
                    { "name", featBore.Name },
                    { "type", featBore.GetTypeName2() },
                    { "description", string.Format(CultureInfo.InvariantCulture, "M{0} somun merkez matkap deligi (Cap={1} mm, Boydan boya)", nominalDiameterMm, minorDiameterMm) }
                });

                // =========================================================================
                // MODULE 4: Inner Bore Countersink Lead-In Chamfer (45-deg Revolve Cut)
                // =========================================================================
                double innerChamferM = Math.Min(pitchM * 0.65, 0.0007);
                IFeature featInnerChamfer = null;
                foreach (IFeature candPlane in candidatePlanes)
                {
                    if (candPlane == null) continue;
                    featInnerChamfer = CreateRevolvedCornerCutAxial(
                        app, doc, candPlane, nutAxisDir3D,
                        -0.002, nutHeightM + 0.002,
                        nutHeightM + 0.0001, boreRadiusM - 0.0002,
                        nutHeightM + 0.0001, majorRadiusM + 0.0001,
                        nutHeightM - innerChamferM, boreRadiusM - 0.0002);
                    if (featInnerChamfer != null) break;
                }

                if (featInnerChamfer != null)
                {
                    try { featInnerChamfer.Name = "Modul4_Ic_Havsa_Pahi"; } catch { }
                    createdModules.Add(new Dictionary<string, object>
                    {
                        { "module", 4 },
                        { "name", featInnerChamfer.Name },
                        { "type", featInnerChamfer.GetTypeName2() },
                        { "description", "Somun ic agiz 45 derece vida giris havsa pahi" }
                    });
                }

                // =========================================================================
                // MODULE 5: 3D Internal Helical Female Thread Cut (M6x1.0)
                // =========================================================================
                if (includeHelicalThread)
                {
                    double volBeforeThread = 0.0;
                    try
                    {
                        var geoBefore = GetSolidGeometrySummary(doc);
                        if (geoBefore.ContainsKey("volume_mm3"))
                            volBeforeThread = Convert.ToDouble(geoBefore["volume_mm3"]);
                    }
                    catch { }

                    doc.ClearSelection2(true);
                    SelectReferencePlane(doc, frontPlane);
                    doc.SketchManager.InsertSketch(true);
                    doc.SketchManager.AddToDB = true;
                    doc.SketchManager.CreateCircleByRadius(0.0, 0.0, 0.0, boreRadiusM);
                    doc.SketchManager.AddToDB = false;

                    double revolutions = nutHeightMm / pitchMm;
                    doc.InsertHelix(
                        false, // Reversed = false (+X from 0 to +nutHeightM)
                        true,  // Clockwise = true
                        false, // Tapered = false
                        false, // Outward = false
                        (int)swHelixDefinedBy_e.swHelixDefinedByHeightAndPitch,
                        nutHeightM,
                        pitchM,
                        revolutions,
                        0.0,
                        0.0);

                    IFeature helixFeat = FindLastFeatureByType(doc, "Helix");
                    if (helixFeat == null)
                    {
                        throw new InvalidOperationException("M6 somun helis unsuru (Helix) olusturulamadi.");
                    }

                    // Internal thread V-profile cuts OUTWARD from boreRadiusM (2.50 mm) to majorRadiusM (3.04 mm)
                    double halfWidthM = pitchM * 0.36;
                    double rApexOuter = majorRadiusM + (pitchM * 0.04); // 3.04 mm (cuts into nut wall)
                    double rBaseInner = boreRadiusM - (pitchM * 0.12);  // 2.38 mm (inside bore to guarantee clean cut)

                    IFeature sweepCutFeat = null;
                    IFeature[] threadPlanes = new IFeature[] { rightPlane, topPlane };
                    double[] signs = new double[] { 1.0, -1.0 };

                    foreach (IFeature candPlane in threadPlanes)
                    {
                        if (candPlane == null || sweepCutFeat != null) continue;
                        foreach (double sgn in signs)
                        {
                            if (sweepCutFeat != null) break;
                            IFeature tryCut = TryCreateThreadSweepCutAxial(
                                app, doc, candPlane, helixFeat, nutAxisDir3D,
                                0.0, sgn * rApexOuter,
                                -halfWidthM, sgn * rBaseInner,
                                +halfWidthM, sgn * rBaseInner);

                            if (tryCut != null)
                            {
                                doc.ForceRebuild3(false);
                                var geoAfter = GetSolidGeometrySummary(doc);
                                double volAfter = geoAfter.ContainsKey("volume_mm3") ? Convert.ToDouble(geoAfter["volume_mm3"]) : volBeforeThread;
                                double removedMm3 = volBeforeThread - volAfter;
                                Logger.Info(string.Format(
                                    CultureInfo.InvariantCulture,
                                    "Nut thread candidate (plane={0}, sgn={1}) -> removed={2:F2} mm^3",
                                    candPlane.Name, sgn, removedMm3));

                                if (removedMm3 > 4.0)
                                {
                                    sweepCutFeat = tryCut;
                                    break;
                                }
                                else
                                {
                                    try
                                    {
                                        doc.ClearSelection2(true);
                                        tryCut.Select2(false, 0);
                                        doc.Extension.DeleteSelection2((int)swDeleteSelectionOptions_e.swDelete_Absorbed);
                                        doc.ForceRebuild3(false);
                                    }
                                    catch { }
                                }
                            }
                        }
                    }

                    if (sweepCutFeat != null)
                    {
                        try { sweepCutFeat.Name = "Modul5_M6_Ic_Vida_Disi"; } catch { }
                        createdModules.Add(new Dictionary<string, object>
                        {
                            { "module", 5 },
                            { "name", sweepCutFeat.Name },
                            { "type", sweepCutFeat.GetTypeName2() },
                            { "helix_feature", helixFeat.Name },
                            { "description", string.Format(CultureInfo.InvariantCulture, "3B Helisel Ic Vida Disi (M{0}x{1}, Kalinlik={2} mm, {3} sarim)", nominalDiameterMm, pitchMm, nutHeightMm, revolutions) }
                        });
                    }
                }
            }
            finally
            {
                try
                {
                    app.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, prevInputDimVal);
                }
                catch { }
            }

            doc.ClearSelection2(true);
            doc.ForceRebuild3(false);
            try { doc.ShowNamedView2("*İzometrik", (int)swStandardViews_e.swIsometricView); } catch { }
            doc.ViewZoomtofit2();

            var nutResult = new Dictionary<string, object>();
            nutResult["success"] = true;
            nutResult["document_title"] = doc.GetTitle();
            nutResult["nut_specification"] = string.Format(CultureInfo.InvariantCulture, "M{0}x{1}", nominalDiameterMm, pitchMm);
            nutResult["nut_height_mm"] = nutHeightMm;
            nutResult["across_flats_mm"] = acrossFlatsMm;
            nutResult["module_count"] = createdModules.Count;
            nutResult["modules"] = createdModules;
            nutResult["geometry_summary"] = GetSolidGeometrySummary(doc);

            return nutResult;
        }

        // 11. Create a 5-Module 3D V8 Engine Block (8000 cc total, 8 x 1000 cc cylinders, 60-degree V-angle)
        public Dictionary<string, object> CreateV8EngineBlock(
            double totalDisplacementCc,
            double cylinderDisplacementCc,
            double vAngleDeg,
            double cylinderBoreMm)
        {
            Logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "CreateV8EngineBlock called: totalCc={0}, cylCc={1}, vAngle={2}deg, bore={3}mm",
                totalDisplacementCc, cylinderDisplacementCc, vAngleDeg, cylinderBoreMm));

            if (totalDisplacementCc <= 0) totalDisplacementCc = 8000.0;
            if (cylinderDisplacementCc <= 0) cylinderDisplacementCc = 1000.0;
            if (vAngleDeg <= 0) vAngleDeg = 60.0;
            if (cylinderBoreMm <= 0) cylinderBoreMm = 108.0; // R = 54 mm

            // Compute exact stroke / bore depth so each cylinder is exactly 1000.00 cc (1,000,000 mm^3)
            double boreRadiusMm = cylinderBoreMm / 2.0;
            double boreAreaMm2 = Math.PI * boreRadiusMm * boreRadiusMm;
            double cylinderVolumeMm3 = cylinderDisplacementCc * 1000.0;
            double strokeDepthMm = cylinderVolumeMm3 / boreAreaMm2; // For B=108mm -> S = 109.1619 mm
            double blockLengthMm = 570.0;

            ISldWorks app = GetConnectedApp(true, true);
            IModelDoc2 doc = (IModelDoc2)app.ActiveDoc;
            if (doc != null && doc.GetType() == (int)swDocumentTypes_e.swDocPART)
            {
                var existingGeo = GetSolidGeometrySummary(doc);
                int bodyCount = existingGeo.ContainsKey("solid_body_count") ? Convert.ToInt32(existingGeo["solid_body_count"]) : 0;
                if (bodyCount > 0)
                {
                    if (string.IsNullOrEmpty(doc.GetPathName()))
                    {
                        try { app.CloseDoc(doc.GetTitle()); } catch { }
                    }
                    CreatePartDocument(null);
                    doc = (IModelDoc2)app.ActiveDoc;
                }
            }
            if (doc == null || doc.GetType() != (int)swDocumentTypes_e.swDocPART)
            {
                CreatePartDocument(null);
                doc = (IModelDoc2)app.ActiveDoc;
            }

            if (doc.SketchManager.ActiveSketch != null)
            {
                doc.SketchManager.InsertSketch(true);
            }

            bool prevInputDimVal = false;
            try
            {
                prevInputDimVal = app.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate);
                app.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, false);
            }
            catch { }

            var createdModules = new List<Dictionary<string, object>>();

            try
            {
                string frontPlaneName;
                IFeature frontPlane = FindReferencePlane(doc, "Front", out frontPlaneName);

                double halfAngleRad = (vAngleDeg / 2.0) * Math.PI / 180.0; // 30 deg = 0.5235988 rad
                double cosHalf = Math.Cos(halfAngleRad); // 0.8660254
                double sinHalf = Math.Sin(halfAngleRad); // 0.5000000

                double deckDistMm = 240.0; // Distance from crankshaft centerline (0,0) along bank axis to Deck Face
                double deckHalfWidthMm = 80.0; // 160 mm wide deck face for 108 mm bore

                // Deck center coordinates in (Y, Z)
                double deckCenterY = deckDistMm * cosHalf; // 207.8461 mm
                double deckCenterZ = deckDistMm * sinHalf; // 120.0000 mm

                // Right Deck endpoints (P2 -> P3, outward normal = (0, +cos30, +sin30))
                double p2Y = deckCenterY + deckHalfWidthMm * sinHalf; // 247.8461 mm
                double p2Z = deckCenterZ - deckHalfWidthMm * cosHalf; // +50.7180 mm
                double p3Y = deckCenterY - deckHalfWidthMm * sinHalf; // 167.8461 mm
                double p3Z = deckCenterZ + deckHalfWidthMm * cosHalf; // +189.2820 mm

                // Lower cylinder wall & crankcase oil pan rail coordinates
                double p4Y = 45.0;
                double p4Z = 122.0;
                double p5Y = -75.0;
                double p5Z = 122.0;
                double valleyBottomY = 185.0;

                // 10-point symmetric 60-deg V8 cross-section in (Y, Z) in meters
                double[][] polyYZ = new double[][]
                {
                    new double[] { MmToMeters(valleyBottomY), 0.0 },        // P1: Valley bottom center
                    new double[] { MmToMeters(p2Y), MmToMeters(+p2Z) },     // P2: Right Deck inner corner
                    new double[] { MmToMeters(p3Y), MmToMeters(+p3Z) },     // P3: Right Deck outer corner
                    new double[] { MmToMeters(p4Y), MmToMeters(+p4Z) },     // P4: Right bank lower wall
                    new double[] { MmToMeters(p5Y), MmToMeters(+p5Z) },     // P5: Right crankcase oil pan rail
                    new double[] { MmToMeters(p5Y), MmToMeters(-p5Z) },     // P6: Left crankcase oil pan rail
                    new double[] { MmToMeters(p4Y), MmToMeters(-p4Z) },     // P7: Left bank lower wall
                    new double[] { MmToMeters(p3Y), MmToMeters(-p3Z) },     // P8: Left Deck outer corner
                    new double[] { MmToMeters(p2Y), MmToMeters(-p2Z) }      // P9: Left Deck inner corner
                };

                // =========================================================================
                // MODULE 1: 60-Degree V8 Main Engine Block Casting (Length = 570 mm)
                // =========================================================================
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, frontPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;

                ISketch skPlane1 = doc.SketchManager.ActiveSketch;
                for (int i = 0; i < polyYZ.Length; i++)
                {
                    int next = (i + 1) % polyYZ.Length;
                    double[] a = ModelToSketchPoint(app, skPlane1, new double[] { 0.0, polyYZ[i][0], polyYZ[i][1] });
                    double[] b = ModelToSketchPoint(app, skPlane1, new double[] { 0.0, polyYZ[next][0], polyYZ[next][1] });
                    doc.SketchManager.CreateLine(a[0], a[1], 0.0, b[0], b[1], 0.0);
                }

                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skBlock = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skBlock.Select2(false, 0);

                double blockLengthM = MmToMeters(blockLengthMm);
                IFeature featBlock = doc.FeatureManager.FeatureExtrusion3(
                    true, false, false, // Forward (+X: 0 to +570 mm)
                    (int)swEndConditions_e.swEndCondBlind, 0,
                    blockLengthM, 0.0,
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false,
                    true, false, true,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false);

                if (featBlock == null)
                {
                    throw new InvalidOperationException("Modul 1 (V8 Motor Ana Blogu) olusturulamadi.");
                }
                try { featBlock.Name = "Modul1_V8_60Derece_Ana_Blok"; } catch { }
                createdModules.Add(new Dictionary<string, object>
                {
                    { "module", 1 },
                    { "name", featBlock.Name },
                    { "type", featBlock.GetTypeName2() },
                    { "status", "Basarili" },
                    { "description", string.Format(CultureInfo.InvariantCulture, "60 derece V8 motor ana govde dokumu (Boy={0} mm, V Acisi={1} derece)", blockLengthMm, vAngleDeg) }
                });

                double boreRadiusM = MmToMeters(boreRadiusMm);
                double strokeDepthM = MmToMeters(strokeDepthMm);

                // =========================================================================
                // MODULE 2: Right Cylinder Bank (+30 deg) — 4 x 1000 cc Cylinders (4000 cc)
                // =========================================================================
                IFace2 rightDeckFace = FindPlanarFaceByNormal(doc, 0.0, +cosHalf, +sinHalf);
                if (rightDeckFace == null)
                {
                    throw new InvalidOperationException("Sag silindir kapak yuzeyi (+30 derece) bulunamadi.");
                }

                doc.ClearSelection2(true);
                ((IEntity)rightDeckFace).Select4(false, null);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;

                ISketch skRightBank = doc.SketchManager.ActiveSketch;
                double[] rightBankXMm = new double[] { 85.0, 215.0, 345.0, 475.0 };
                foreach (double xMm in rightBankXMm)
                {
                    double[] c3D = new double[] { MmToMeters(xMm), MmToMeters(deckCenterY), MmToMeters(+deckCenterZ) };
                    double[] cSk = ModelToSketchPoint(app, skRightBank, c3D);
                    doc.SketchManager.CreateCircleByRadius(cSk[0], cSk[1], 0.0, boreRadiusM);
                }

                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skRightCyls = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skRightCyls.Select2(false, 0);

                IFeature featRightCyls = doc.FeatureManager.FeatureCut4(
                    true, false, false,
                    (int)swEndConditions_e.swEndCondBlind, 0,
                    strokeDepthM, 0.0,
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false, false,
                    false, true, false, false, false,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false, false);

                if (featRightCyls == null)
                {
                    throw new InvalidOperationException("Modul 2 (Sag Bank 4x1000cc Silindirler) olusturulamadi.");
                }
                try { featRightCyls.Name = "Modul2_Sag_Bank_4x1000cc_Silindirler"; } catch { }
                createdModules.Add(new Dictionary<string, object>
                {
                    { "module", 2 },
                    { "name", featRightCyls.Name },
                    { "type", featRightCyls.GetTypeName2() },
                    { "status", "Basarili" },
                    { "bank_displacement_cc", Math.Round(4.0 * cylinderDisplacementCc, 1) },
                    { "description", string.Format(CultureInfo.InvariantCulture, "Sag Bank (+30 derece) 4 adet silindir (Cap={0} mm, Strok={1:F2} mm, 4 x 1000 cc = 4000 cc)", cylinderBoreMm, strokeDepthMm) }
                });

                // =========================================================================
                // MODULE 3: Left Cylinder Bank (-30 deg) — 4 x 1000 cc Cylinders (4000 cc)
                // =========================================================================
                IFace2 leftDeckFace = FindPlanarFaceByNormal(doc, 0.0, +cosHalf, -sinHalf);
                if (leftDeckFace == null)
                {
                    throw new InvalidOperationException("Sol silindir kapak yuzeyi (-30 derece) bulunamadi.");
                }

                doc.ClearSelection2(true);
                ((IEntity)leftDeckFace).Select4(false, null);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;

                ISketch skLeftBank = doc.SketchManager.ActiveSketch;
                double[] leftBankXMm = new double[] { 95.0, 225.0, 355.0, 485.0 };
                foreach (double xMm in leftBankXMm)
                {
                    double[] c3D = new double[] { MmToMeters(xMm), MmToMeters(deckCenterY), MmToMeters(-deckCenterZ) };
                    double[] cSk = ModelToSketchPoint(app, skLeftBank, c3D);
                    doc.SketchManager.CreateCircleByRadius(cSk[0], cSk[1], 0.0, boreRadiusM);
                }

                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skLeftCyls = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skLeftCyls.Select2(false, 0);

                IFeature featLeftCyls = doc.FeatureManager.FeatureCut4(
                    true, false, false,
                    (int)swEndConditions_e.swEndCondBlind, 0,
                    strokeDepthM, 0.0,
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false, false,
                    false, true, false, false, false,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false, false);

                if (featLeftCyls == null)
                {
                    throw new InvalidOperationException("Modul 3 (Sol Bank 4x1000cc Silindirler) olusturulamadi.");
                }
                try { featLeftCyls.Name = "Modul3_Sol_Bank_4x1000cc_Silindirler"; } catch { }
                createdModules.Add(new Dictionary<string, object>
                {
                    { "module", 3 },
                    { "name", featLeftCyls.Name },
                    { "type", featLeftCyls.GetTypeName2() },
                    { "status", "Basarili" },
                    { "bank_displacement_cc", Math.Round(4.0 * cylinderDisplacementCc, 1) },
                    { "description", string.Format(CultureInfo.InvariantCulture, "Sol Bank (-30 derece) 4 adet silindir (Cap={0} mm, Strok={1:F2} mm, 4 x 1000 cc = 4000 cc)", cylinderBoreMm, strokeDepthMm) }
                });

                // =========================================================================
                // MODULE 4: Crankshaft Main Tunnel & Camshaft Valley Tunnel
                // =========================================================================
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, frontPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;

                ISketch skCrank = doc.SketchManager.ActiveSketch;
                // Crankshaft main journal bore at (Y = 0, Z = 0), diameter = 96 mm (R = 48 mm)
                double[] crankCenterSk = ModelToSketchPoint(app, skCrank, new double[] { 0.0, 0.0, 0.0 });
                doc.SketchManager.CreateCircleByRadius(crankCenterSk[0], crankCenterSk[1], 0.0, MmToMeters(48.0));

                // Camshaft / balance shaft gallery at (Y = 120 mm, Z = 0), diameter = 48 mm (R = 24 mm)
                double[] camCenterSk = ModelToSketchPoint(app, skCrank, new double[] { 0.0, MmToMeters(120.0), 0.0 });
                doc.SketchManager.CreateCircleByRadius(camCenterSk[0], camCenterSk[1], 0.0, MmToMeters(24.0));

                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skCrankFeat = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skCrankFeat.Select2(false, 0);

                IFeature featCrankTunnel = doc.FeatureManager.FeatureCut4(
                    false, false, false,
                    (int)swEndConditions_e.swEndCondBlind,
                    (int)swEndConditions_e.swEndCondBlind,
                    blockLengthM * 1.2,
                    blockLengthM * 1.2,
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false, false,
                    false, true, false, false, false,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false, false);

                if (featCrankTunnel == null)
                {
                    throw new InvalidOperationException("Modul 4 (Krank Mili ve Eksantrik Tuneli) olusturulamadi.");
                }
                try { featCrankTunnel.Name = "Modul4_Krank_ve_Eksantrik_Tuneli"; } catch { }
                createdModules.Add(new Dictionary<string, object>
                {
                    { "module", 4 },
                    { "name", featCrankTunnel.Name },
                    { "type", featCrankTunnel.GetTypeName2() },
                    { "status", "Basarili" },
                    { "description", "Ana krank mili yatagi tuneli (Cap=96 mm) ve eksantrik mili galerisi (Cap=48 mm)" }
                });

                // =========================================================================
                // MODULE 5: Longitudinal Coolant Water Jacket & Oil Gallery Channels
                // =========================================================================
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, frontPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;

                ISketch skCoolant = doc.SketchManager.ActiveSketch;
                double[][] galleryCentersYZ = new double[][]
                {
                    new double[] { MmToMeters(75.0), MmToMeters(+85.0) },
                    new double[] { MmToMeters(75.0), MmToMeters(-85.0) },
                    new double[] { MmToMeters(-35.0), MmToMeters(+85.0) },
                    new double[] { MmToMeters(-35.0), MmToMeters(-85.0) }
                };
                foreach (double[] gYZ in galleryCentersYZ)
                {
                    double[] gSk = ModelToSketchPoint(app, skCoolant, new double[] { 0.0, gYZ[0], gYZ[1] });
                    doc.SketchManager.CreateCircleByRadius(gSk[0], gSk[1], 0.0, MmToMeters(16.0));
                }

                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skCoolantFeat = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skCoolantFeat.Select2(false, 0);

                IFeature featCoolant = doc.FeatureManager.FeatureCut4(
                    false, false, false,
                    (int)swEndConditions_e.swEndCondBlind,
                    (int)swEndConditions_e.swEndCondBlind,
                    blockLengthM * 1.2,
                    blockLengthM * 1.2,
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false, false,
                    false, true, false, false, false,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false, false);

                if (featCoolant == null)
                {
                    throw new InvalidOperationException("Modul 5 ( Sogutma Suyu ve Yag Kanallari) olusturulamadi.");
                }
                try { featCoolant.Name = "Modul5_Sogutma_ve_Yag_Kanallari"; } catch { }
                createdModules.Add(new Dictionary<string, object>
                {
                    { "module", 5 },
                    { "name", featCoolant.Name },
                    { "type", featCoolant.GetTypeName2() },
                    { "status", "Basarili" },
                    { "description", "Blok boyu sogutma suyu ceketi ve ana yaglama galerileri (4 x Cap=32 mm)" }
                });
            }
            finally
            {
                try
                {
                    app.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, prevInputDimVal);
                }
                catch { }
            }

            doc.ClearSelection2(true);
            doc.ForceRebuild3(false);
            try { doc.ShowNamedView2("*İzometrik", (int)swStandardViews_e.swIsometricView); } catch { }
            doc.ViewZoomtofit2();

            var v8Result = new Dictionary<string, object>();
            v8Result["success"] = true;
            v8Result["status"] = "Basarili";
            v8Result["document_title"] = doc.GetTitle();
            v8Result["engine_configuration"] = "V8";
            v8Result["v_angle_deg"] = vAngleDeg;
            v8Result["cylinder_count"] = 8;
            v8Result["cylinder_bore_mm"] = cylinderBoreMm;
            v8Result["cylinder_stroke_mm"] = Math.Round(strokeDepthMm, 2);
            v8Result["single_cylinder_cc"] = Math.Round(cylinderDisplacementCc, 2);
            v8Result["total_displacement_cc"] = Math.Round(8.0 * cylinderDisplacementCc, 2);
            v8Result["block_length_mm"] = blockLengthMm;
            v8Result["module_count"] = createdModules.Count;
            v8Result["modules"] = createdModules;
            v8Result["geometry_summary"] = GetSolidGeometrySummary(doc);

            return v8Result;
        }

        private IFace2 FindPlanarFaceByNormal(IModelDoc2 doc, double targetNx, double targetNy, double targetNz)
        {
            IPartDoc part = doc as IPartDoc;
            if (part == null) return null;

            object[] bodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            if (bodies == null || bodies.Length == 0) return null;

            IFace2 bestFace = null;
            double bestScore = -1.0;

            foreach (object bObj in bodies)
            {
                IBody2 body = bObj as IBody2;
                if (body == null) continue;
                object[] faces = body.GetFaces() as object[];
                if (faces == null) continue;

                foreach (object fObj in faces)
                {
                    IFace2 face = fObj as IFace2;
                    if (face == null) continue;
                    try
                    {
                        double[] n = face.Normal as double[];
                        if (n != null && n.Length >= 3)
                        {
                            double dot = n[0] * targetNx + n[1] * targetNy + n[2] * targetNz;
                            if (dot > 0.96)
                            {
                                double area = face.GetArea();
                                if (area > bestScore)
                                {
                                    bestScore = area;
                                    bestFace = face;
                                }
                            }
                        }
                    }
                    catch { }
                }
            }

            return bestFace;
        }

        // 12. Create a Precision 6-Slot Geneva Wheel (Maltese Cross) with DIN 6885-1 Center Bore & Keyway, Fillets, and Chamfers
        public Dictionary<string, object> CreateGenevaWheel(
            double outerDiameterMm,
            double thicknessMm,
            int slotCount,
            double slotWidthMm,
            double slotLengthMm,
            double lockingArcRadiusMm,
            double boreDiameterMm,
            double keywayWidthMm,
            double keywayTotalDepthMm,
            double slotFilletRadiusMm,
            double edgeChamferSizeMm)
        {
            Logger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "CreateGenevaWheel called: OD={0}mm, thick={1}mm, slots={2}, slotW={3}mm, slotL={4}mm, lockR={5}mm, bore={6}mm",
                outerDiameterMm, thicknessMm, slotCount, slotWidthMm, slotLengthMm, lockingArcRadiusMm, boreDiameterMm));

            if (outerDiameterMm <= 0) outerDiameterMm = 120.0;
            if (thicknessMm <= 0) thicknessMm = 12.0;
            if (slotCount <= 2) slotCount = 6;
            if (slotWidthMm <= 0) slotWidthMm = 8.0;
            if (slotLengthMm <= 0) slotLengthMm = 32.0;
            if (lockingArcRadiusMm <= 0) lockingArcRadiusMm = 25.0;
            if (boreDiameterMm <= 0) boreDiameterMm = 20.0;
            if (keywayWidthMm <= 0) keywayWidthMm = 6.0;
            if (keywayTotalDepthMm <= 0) keywayTotalDepthMm = 22.8;
            if (slotFilletRadiusMm <= 0) slotFilletRadiusMm = 1.0;
            if (edgeChamferSizeMm <= 0) edgeChamferSizeMm = 0.5;

            ISldWorks app = GetConnectedApp(true, true);
            IModelDoc2 doc = (IModelDoc2)app.ActiveDoc;
            if (doc != null && doc.GetType() == (int)swDocumentTypes_e.swDocPART)
            {
                var existingGeo = GetSolidGeometrySummary(doc);
                int bodyCount = existingGeo.ContainsKey("solid_body_count") ? Convert.ToInt32(existingGeo["solid_body_count"]) : 0;
                if (bodyCount > 0)
                {
                    if (string.IsNullOrEmpty(doc.GetPathName()))
                    {
                        try { app.CloseDoc(doc.GetTitle()); } catch { }
                    }
                    CreatePartDocument(null);
                    doc = (IModelDoc2)app.ActiveDoc;
                }
            }
            if (doc == null || doc.GetType() != (int)swDocumentTypes_e.swDocPART)
            {
                CreatePartDocument(null);
                doc = (IModelDoc2)app.ActiveDoc;
            }

            if (doc.SketchManager.ActiveSketch != null)
            {
                doc.SketchManager.InsertSketch(true);
            }

            bool prevInputDimVal = false;
            try
            {
                prevInputDimVal = app.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate);
                app.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, false);
            }
            catch { }

            var createdModules = new List<Dictionary<string, object>>();

            try
            {
                string frontPlaneName;
                IFeature frontPlane = FindReferencePlane(doc, "Front", out frontPlaneName);

                double outerRadiusM = MmToMeters(outerDiameterMm / 2.0); // 60 mm = 0.060 m
                double thicknessM = MmToMeters(thicknessMm);             // 12 mm = 0.012 m
                double halfThickM = thicknessM / 2.0;                    // 6 mm = 0.006 m
                double slotHalfWidthM = MmToMeters(slotWidthMm / 2.0);   // 4 mm = 0.004 m
                double slotBottomCenterRadiusM = MmToMeters((outerDiameterMm / 2.0) - slotLengthMm + (slotWidthMm / 2.0)); // 60 - 32 + 4 = 32 mm
                double lockRadiusM = MmToMeters(lockingArcRadiusMm);     // 25 mm = 0.025 m
                double lockCenterDistM = MmToMeters((outerDiameterMm / 2.0) + (lockingArcRadiusMm * 0.48)); // 72 mm center distance
                double boreRadiusM = MmToMeters(boreDiameterMm / 2.0);   // 10 mm = 0.010 m
                double keyHalfWidthM = MmToMeters(keywayWidthMm / 2.0);  // 3 mm = 0.003 m
                double keyTopYM = MmToMeters(keywayTotalDepthMm - (boreDiameterMm / 2.0)); // 22.8 - 10 = 12.8 mm

                // =========================================================================
                // STEP 2: Base Hub & Outer Disk (Diameter = 120 mm, Mid-Plane Extrude = 12 mm)
                // =========================================================================
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, frontPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;
                doc.SketchManager.CreateCircleByRadius(0.0, 0.0, 0.0, outerRadiusM);
                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skDisk = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skDisk.Select2(false, 0);

                IFeature featBaseDisk = doc.FeatureManager.FeatureExtrusion3(
                    true, false, false,
                    (int)swEndConditions_e.swEndCondMidPlane, 0,
                    thicknessM, 0.0,
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false,
                    true, false, true,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false);

                if (featBaseDisk == null)
                {
                    throw new InvalidOperationException("Step 2 (Base-Extrude 120x12mm Disk) olusturulamadi.");
                }
                try { featBaseDisk.Name = "Base_Extrude_Disk_120x12"; } catch { }
                createdModules.Add(new Dictionary<string, object>
                {
                    { "module", 1 },
                    { "name", featBaseDisk.Name },
                    { "type", featBaseDisk.GetTypeName2() },
                    { "status", "Basarili" },
                    { "description", string.Format(CultureInfo.InvariantCulture, "Ana Cenevre disli diski (Cap={0} mm, Orta Duzlem Kalinlik={1} mm)", outerDiameterMm, thicknessMm) }
                });

                // Detect extrusion axis (X-Axis in Parça.prtdot, or Z-Axis)
                bool axisIsX = false;
                try
                {
                    var diskGeo = GetSolidGeometrySummary(doc);
                    double sx = diskGeo.ContainsKey("exact_size_x_mm") ? Convert.ToDouble(diskGeo["exact_size_x_mm"]) : 0.0;
                    double sz = diskGeo.ContainsKey("exact_size_z_mm") ? Convert.ToDouble(diskGeo["exact_size_z_mm"]) : 0.0;
                    if (Math.Abs(sx - thicknessMm) < Math.Abs(sz - thicknessMm))
                    {
                        axisIsX = true;
                    }
                }
                catch { }

                // Helper to map (axial, inPlaneY, inPlaneZ) to 3D model coordinates
                Func<double, double, double, double[]> toModel3D = (ax, py, pz) =>
                    axisIsX ? new double[] { ax, py, pz } : new double[] { pz, py, ax };

                // =========================================================================
                // STEP 3: Slot & Locking Arc Geometry on Front Face of Base-Extrude
                // =========================================================================
                IFace2 frontDiskFace = axisIsX
                    ? FindPlanarFaceByNormal(doc, +1.0, 0.0, 0.0)
                    : FindPlanarFaceByNormal(doc, 0.0, 0.0, +1.0);

                doc.ClearSelection2(true);
                if (frontDiskFace != null)
                {
                    ((IEntity)frontDiskFace).Select4(false, null);
                }
                else
                {
                    SelectReferencePlane(doc, frontPlane);
                }

                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;

                ISketch skSlotAndCam = doc.SketchManager.ActiveSketch;
                double faceAxialM = frontDiskFace != null ? halfThickM : 0.0;

                // 3A. Drive Pin Slot aligned with vertical +Y axis (0 deg):
                // Semicircular bottom arc (R = 4 mm) centered at (Y = 32 mm, Z = 0)
                double slotOuterCapYM = outerRadiusM + MmToMeters(5.0); // 65 mm (outside 60 mm perimeter for clean cut)
                double[] cArc = ModelToSketchPoint(app, skSlotAndCam, toModel3D(faceAxialM, slotBottomCenterRadiusM, 0.0));
                double[] pLeftBot = ModelToSketchPoint(app, skSlotAndCam, toModel3D(faceAxialM, slotBottomCenterRadiusM, -slotHalfWidthM));
                double[] pRightBot = ModelToSketchPoint(app, skSlotAndCam, toModel3D(faceAxialM, slotBottomCenterRadiusM, +slotHalfWidthM));
                double[] pArcMid = ModelToSketchPoint(app, skSlotAndCam, toModel3D(faceAxialM, slotBottomCenterRadiusM - slotHalfWidthM, 0.0));
                double[] pLeftTop = ModelToSketchPoint(app, skSlotAndCam, toModel3D(faceAxialM, slotOuterCapYM, -slotHalfWidthM));
                double[] pRightTop = ModelToSketchPoint(app, skSlotAndCam, toModel3D(faceAxialM, slotOuterCapYM, +slotHalfWidthM));

                double crossSlot = (pLeftBot[0] - cArc[0]) * (pArcMid[1] - cArc[1]) - (pLeftBot[1] - cArc[1]) * (pArcMid[0] - cArc[0]);
                short slotArcDir = crossSlot > 0 ? (short)1 : (short)-1;

                // Draw closed Drive Pin Slot contour (3 lines + 1 tangent R=4mm bottom semicircle)
                doc.SketchManager.CreateArc(cArc[0], cArc[1], 0.0, pLeftBot[0], pLeftBot[1], 0.0, pRightBot[0], pRightBot[1], 0.0, slotArcDir);
                doc.SketchManager.CreateLine(pRightBot[0], pRightBot[1], 0.0, pRightTop[0], pRightTop[1], 0.0);
                doc.SketchManager.CreateLine(pRightTop[0], pRightTop[1], 0.0, pLeftTop[0], pLeftTop[1], 0.0);
                doc.SketchManager.CreateLine(pLeftTop[0], pLeftTop[1], 0.0, pLeftBot[0], pLeftBot[1], 0.0);

                // 3B. Locking Radius (Holding Cam Cutout, R = 25 mm at 30 deg offset from vertical slot)
                double lockAngleRad = 30.0 * Math.PI / 180.0;
                double lockCenterYM = lockCenterDistM * Math.Cos(lockAngleRad);
                double lockCenterZM = lockCenterDistM * Math.Sin(lockAngleRad);
                double[] cLock = ModelToSketchPoint(app, skSlotAndCam, toModel3D(faceAxialM, lockCenterYM, lockCenterZM));
                doc.SketchManager.CreateCircleByRadius(cLock[0], cLock[1], 0.0, lockRadiusM);

                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skSlotCamFeat = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skSlotCamFeat.Select2(false, 0);

                IFeature featSingleSlotCamCut = doc.FeatureManager.FeatureCut4(
                    false, false, false,
                    (int)swEndConditions_e.swEndCondBlind,
                    (int)swEndConditions_e.swEndCondBlind,
                    thicknessM * 2.0,
                    thicknessM * 2.0,
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false, false,
                    false, true, false, false, false,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false, false);

                if (featSingleSlotCamCut == null)
                {
                    throw new InvalidOperationException("Step 3 (Slot & Locking Arc Cut-Extrude) olusturulamadi.");
                }
                try { featSingleSlotCamCut.Name = "Slot_And_Locking_Arc_Cut1"; } catch { }
                createdModules.Add(new Dictionary<string, object>
                {
                    { "module", 2 },
                    { "name", featSingleSlotCamCut.Name },
                    { "type", featSingleSlotCamCut.GetTypeName2() },
                    { "status", "Basarili" },
                    { "description", string.Format(CultureInfo.InvariantCulture, "Tahrik pimi kanali (Genislik={0} mm, Boy={1} mm, R=4 mm teget taban) + 30 derece Kilit Yay Kesmesi (R={2} mm)", slotWidthMm, slotLengthMm, lockingArcRadiusMm) }
                });

                // =========================================================================
                // STEP 4: Circular Pattern (6 Instances Equally Spaced over 360 Degrees)
                // =========================================================================
                IFace2 outerCylFace = FindCylindricalFace(doc, outerRadiusM);
                doc.ClearSelection2(true);
                if (outerCylFace != null)
                {
                    ISelectionMgr selMgr = (ISelectionMgr)doc.SelectionManager;
                    SelectData selDataAxis = (SelectData)selMgr.CreateSelectData();
                    selDataAxis.Mark = 1; // Mark 1 = Axis of revolution (cylindrical face)
                    ((IEntity)outerCylFace).Select4(true, selDataAxis);
                }
                featSingleSlotCamCut.Select2(true, 4); // Mark 4 = Feature to pattern

                IFeature featCircPattern = doc.FeatureManager.FeatureCircularPattern4(
                    slotCount,
                    2.0 * Math.PI,
                    false,
                    "NULL",
                    false,
                    true,
                    false);

                if (featCircPattern == null)
                {
                    throw new InvalidOperationException("Step 4 (6x Circular Pattern) olusturulamadi.");
                }
                try { featCircPattern.Name = "CircularPattern_6x_Slots_And_Cams"; } catch { }
                createdModules.Add(new Dictionary<string, object>
                {
                    { "module", 3 },
                    { "name", featCircPattern.Name },
                    { "type", featCircPattern.GetTypeName2() },
                    { "status", "Basarili" },
                    { "description", string.Format(CultureInfo.InvariantCulture, "{0} adet esit aralikli (360 derece) Dairesel Cogaltma (Malta Haci / Cenevre Carki)", slotCount) }
                });

                // =========================================================================
                // STEP 5: Center Bore (D = 20 mm) & DIN 6885-1 JS9 Keyway (6 mm x 22.8 mm)
                // =========================================================================
                IFace2 frontHubFace = axisIsX
                    ? FindPlanarFaceByNormal(doc, +1.0, 0.0, 0.0)
                    : FindPlanarFaceByNormal(doc, 0.0, 0.0, +1.0);

                doc.ClearSelection2(true);
                if (frontHubFace != null)
                {
                    ((IEntity)frontHubFace).Select4(false, null);
                }
                else
                {
                    SelectReferencePlane(doc, frontPlane);
                }

                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;

                ISketch skBoreKey = doc.SketchManager.ActiveSketch;
                double yJoinM = Math.Sqrt(boreRadiusM * boreRadiusM - keyHalfWidthM * keyHalfWidthM); // sqrt(10^2 - 3^2) = 9.539392 mm

                double[] cOrigin = ModelToSketchPoint(app, skBoreKey, toModel3D(faceAxialM, 0.0, 0.0));
                double[] pKeyRightJoin = ModelToSketchPoint(app, skBoreKey, toModel3D(faceAxialM, +yJoinM, +keyHalfWidthM));
                double[] pKeyLeftJoin = ModelToSketchPoint(app, skBoreKey, toModel3D(faceAxialM, +yJoinM, -keyHalfWidthM));
                double[] pKeyLeftTop = ModelToSketchPoint(app, skBoreKey, toModel3D(faceAxialM, +keyTopYM, -keyHalfWidthM));
                double[] pKeyRightTop = ModelToSketchPoint(app, skBoreKey, toModel3D(faceAxialM, +keyTopYM, +keyHalfWidthM));
                double[] pBoreRightSide = ModelToSketchPoint(app, skBoreKey, toModel3D(faceAxialM, 0.0, +boreRadiusM));

                double crossBore = (pKeyRightJoin[0] - cOrigin[0]) * (pBoreRightSide[1] - cOrigin[1]) - (pKeyRightJoin[1] - cOrigin[1]) * (pBoreRightSide[0] - cOrigin[0]);
                short boreArcDir = crossBore > 0 ? (short)1 : (short)-1;

                // Single closed keyhole contour: 325-deg major bore arc + 3 keyway lines
                doc.SketchManager.CreateArc(cOrigin[0], cOrigin[1], 0.0, pKeyRightJoin[0], pKeyRightJoin[1], 0.0, pKeyLeftJoin[0], pKeyLeftJoin[1], 0.0, boreArcDir);
                doc.SketchManager.CreateLine(pKeyLeftJoin[0], pKeyLeftJoin[1], 0.0, pKeyLeftTop[0], pKeyLeftTop[1], 0.0);
                doc.SketchManager.CreateLine(pKeyLeftTop[0], pKeyLeftTop[1], 0.0, pKeyRightTop[0], pKeyRightTop[1], 0.0);
                doc.SketchManager.CreateLine(pKeyRightTop[0], pKeyRightTop[1], 0.0, pKeyRightJoin[0], pKeyRightJoin[1], 0.0);

                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skBoreKeyFeat = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skBoreKeyFeat.Select2(false, 0);

                IFeature featBoreKeyCut = doc.FeatureManager.FeatureCut4(
                    false, false, false,
                    (int)swEndConditions_e.swEndCondBlind,
                    (int)swEndConditions_e.swEndCondBlind,
                    thicknessM * 2.0,
                    thicknessM * 2.0,
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false, false,
                    false, true, false, false, false,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false, false);

                if (featBoreKeyCut == null)
                {
                    throw new InvalidOperationException("Step 5 (Center Bore & DIN 6885-1 Keyway Cut-Extrude) olusturulamadi.");
                }
                try { featBoreKeyCut.Name = "Center_Bore_20mm_And_DIN6885_Keyway"; } catch { }
                createdModules.Add(new Dictionary<string, object>
                {
                    { "module", 4 },
                    { "name", featBoreKeyCut.Name },
                    { "type", featBoreKeyCut.GetTypeName2() },
                    { "status", "Basarili" },
                    { "description", string.Format(CultureInfo.InvariantCulture, "Merkez mil deligi (Cap={0} mm) ve DIN 6885-1 JS9 kama kanali (Genislik={1} mm, Toplam Derinlik={2} mm)", boreDiameterMm, keywayWidthMm, keywayTotalDepthMm) }
                });

                // =========================================================================
                // STEP 6A: 1.0 mm Stress-Relief Fillet on Drive Slot Inner Entry Edges
                // =========================================================================
                int selectedSlotEdges = SelectAxialEdgesAtRadiusRange(
                    doc, axisIsX, thicknessM,
                    outerRadiusM - MmToMeters(1.2),
                    outerRadiusM + MmToMeters(0.8));

                IFeature featSlotFillet = null;
                if (selectedSlotEdges > 0)
                {
                    try
                    {
                        ISimpleFilletFeatureData2 filletData = (ISimpleFilletFeatureData2)doc.FeatureManager.CreateDefinition((int)swFeatureNameID_e.swFmFillet);
                        if (filletData != null)
                        {
                            filletData.Initialize((int)swSimpleFilletType_e.swConstRadiusFillet);
                            filletData.AsymmetricFillet = false;
                            filletData.DefaultRadius = MmToMeters(slotFilletRadiusMm);
                            filletData.PropagateToTangentFaces = true;
                            featSlotFillet = doc.FeatureManager.CreateFeature(filletData);
                        }
                    }
                    catch { }
                }

                if (featSlotFillet != null)
                {
                    try { featSlotFillet.Name = "Slot_Entry_Fillet_1mm"; } catch { }
                    createdModules.Add(new Dictionary<string, object>
                    {
                        { "module", 5 },
                        { "name", featSlotFillet.Name },
                        { "type", featSlotFillet.GetTypeName2() },
                        { "status", "Basarili" },
                        { "edges_filleted", selectedSlotEdges },
                        { "description", string.Format(CultureInfo.InvariantCulture, "Tahrik kanali giris koselerinde R={0} mm gerilme giderici radus ({1} kenar)", slotFilletRadiusMm, selectedSlotEdges) }
                    });
                }

                // =========================================================================
                // STEP 6B: 0.5 mm x 45° Chamfer on Outer Perimeter & Center Bore Edges
                // =========================================================================
                int selectedChamferEdges = SelectFacePerimeterAndBoreEdges(doc, axisIsX, halfThickM, outerRadiusM, boreRadiusM);
                IFeature featChamfer = null;
                if (selectedChamferEdges > 0)
                {
                    try
                    {
                        featChamfer = doc.FeatureManager.InsertFeatureChamfer(
                            (int)swFeatureChamferOption_e.swFeatureChamferTangentPropagation,
                            (int)swChamferType_e.swChamferAngleDistance,
                            MmToMeters(edgeChamferSizeMm),
                            Math.PI / 4.0,
                            0.0, 0.0, 0.0, 0.0);
                    }
                    catch { }
                }

                if (featChamfer != null)
                {
                    try { featChamfer.Name = "Perimeter_And_Bore_Chamfer_0_5mm"; } catch { }
                    createdModules.Add(new Dictionary<string, object>
                    {
                        { "module", 6 },
                        { "name", featChamfer.Name },
                        { "type", featChamfer.GetTypeName2() },
                        { "status", "Basarili" },
                        { "edges_chamfered", selectedChamferEdges },
                        { "description", string.Format(CultureInfo.InvariantCulture, "Dis cevre ve merkez mil deligi kenarlarinda {0} mm x 45 derece pah", edgeChamferSizeMm) }
                    });
                }
            }
            finally
            {
                try
                {
                    app.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, prevInputDimVal);
                }
                catch { }
            }

            doc.ClearSelection2(true);
            doc.ForceRebuild3(false);
            try { doc.ShowNamedView2("*İzometrik", (int)swStandardViews_e.swIsometricView); } catch { }
            doc.ViewZoomtofit2();

            var genevaResult = new Dictionary<string, object>();
            genevaResult["success"] = true;
            genevaResult["status"] = "Basarili";
            genevaResult["document_title"] = doc.GetTitle();
            genevaResult["outer_diameter_mm"] = outerDiameterMm;
            genevaResult["thickness_mm"] = thicknessMm;
            genevaResult["slot_count"] = slotCount;
            genevaResult["slot_width_mm"] = slotWidthMm;
            genevaResult["slot_length_mm"] = slotLengthMm;
            genevaResult["locking_arc_radius_mm"] = lockingArcRadiusMm;
            genevaResult["bore_diameter_mm"] = boreDiameterMm;
            genevaResult["keyway_width_mm"] = keywayWidthMm;
            genevaResult["keyway_total_depth_mm"] = keywayTotalDepthMm;
            genevaResult["module_count"] = createdModules.Count;
            genevaResult["modules"] = createdModules;
            genevaResult["geometry_summary"] = GetSolidGeometrySummary(doc);

            return genevaResult;
        }

        private IFace2 FindCylindricalFace(IModelDoc2 doc, double expectedRadiusM)
        {
            IPartDoc part = doc as IPartDoc;
            if (part == null) return null;

            object[] bodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            if (bodies == null) return null;

            IFace2 bestFace = null;
            double bestDiff = double.MaxValue;

            foreach (object bObj in bodies)
            {
                IBody2 body = bObj as IBody2;
                if (body == null) continue;
                object[] faces = body.GetFaces() as object[];
                if (faces == null) continue;

                foreach (object fObj in faces)
                {
                    IFace2 face = fObj as IFace2;
                    if (face == null) continue;
                    try
                    {
                        ISurface surf = face.GetSurface() as ISurface;
                        if (surf != null && surf.IsCylinder())
                        {
                            double[] cylParams = surf.CylinderParams as double[];
                            if (cylParams != null && cylParams.Length >= 7)
                            {
                                double r = cylParams[6];
                                double diff = Math.Abs(r - expectedRadiusM);
                                if (diff < bestDiff)
                                {
                                    bestDiff = diff;
                                    bestFace = face;
                                }
                            }
                        }
                    }
                    catch { }
                }
            }

            return bestFace;
        }

        private int SelectAxialEdgesAtRadiusRange(IModelDoc2 doc, bool axisIsX, double expectedLengthM, double minRadiusM, double maxRadiusM)
        {
            doc.ClearSelection2(true);
            IPartDoc part = doc as IPartDoc;
            if (part == null) return 0;

            object[] bodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            if (bodies == null) return 0;

            ISelectionMgr selMgr = (ISelectionMgr)doc.SelectionManager;
            SelectData selData = (SelectData)selMgr.CreateSelectData();
            selData.Mark = 1;

            int count = 0;
            foreach (object bObj in bodies)
            {
                IBody2 body = bObj as IBody2;
                if (body == null) continue;
                object[] edges = body.GetEdges() as object[];
                if (edges == null) continue;

                foreach (object eObj in edges)
                {
                    IEdge edge = eObj as IEdge;
                    if (edge == null) continue;
                    try
                    {
                        IVertex sv = edge.GetStartVertex() as IVertex;
                        IVertex ev = edge.GetEndVertex() as IVertex;
                        if (sv == null || ev == null) continue;

                        double[] p1 = sv.GetPoint() as double[];
                        double[] p2 = ev.GetPoint() as double[];
                        if (p1 == null || p2 == null) continue;

                        double dAx = axisIsX ? Math.Abs(p1[0] - p2[0]) : Math.Abs(p1[2] - p2[2]);
                        double r1 = axisIsX ? Math.Sqrt(p1[1] * p1[1] + p1[2] * p1[2]) : Math.Sqrt(p1[0] * p1[0] + p1[1] * p1[1]);
                        double r2 = axisIsX ? Math.Sqrt(p2[1] * p2[1] + p2[2] * p2[2]) : Math.Sqrt(p2[0] * p2[0] + p2[1] * p2[1]);

                        if (Math.Abs(dAx - expectedLengthM) < 0.001 &&
                            Math.Abs(r1 - r2) < 0.0005 &&
                            r1 >= minRadiusM && r1 <= maxRadiusM)
                        {
                            if (((IEntity)edge).Select4(true, selData))
                            {
                                count++;
                            }
                        }
                    }
                    catch { }
                }
            }

            return count;
        }

        // =========================================================================
        // Tool 14: create_centrifugal_impeller (5-Blade Semi-Open Centrifugal Pump Impeller)
        // =========================================================================
        public Dictionary<string, object> CreateCentrifugalImpeller(
            double baseDiameterMm = 130.0,
            double noseDiameterMm = 36.0,
            double axialHeightMm = 35.0,
            double backplateThicknessMm = 6.0,
            double hubCurveRadiusMm = 45.0,
            double bladeTipPlaneOffsetMm = 28.0,
            double bladeInletRadiusMm = 20.0,
            double bladeOutletRadiusMm = 60.0,
            double bladeBaseSweepDeg = 50.0,
            double bladeTipSweepDeg = 65.0,
            double bladeBaseThicknessMm = 3.0,
            double bladeTipThicknessMm = 2.0,
            int bladeCount = 5,
            double boreDiameterMm = 22.0,
            double keywayWidthMm = 6.0,
            double keywayTotalDepthMm = 24.8,
            double bladeRootFilletMm = 1.5,
            double noseFilletMm = 3.0)
        {
            Logger.Info(string.Format(CultureInfo.InvariantCulture,
                "CreateCentrifugalImpeller called: baseD={0}mm, noseD={1}mm, H={2}mm, blades={3}, boreD={4}mm",
                baseDiameterMm, noseDiameterMm, axialHeightMm, bladeCount, boreDiameterMm));

            ISldWorks app = GetConnectedApp(true, true);
            IModelDoc2 doc = (IModelDoc2)app.ActiveDoc;
            if (doc == null || doc.GetType() != (int)swDocumentTypes_e.swDocPART)
            {
                CreatePartDocument(null);
                doc = (IModelDoc2)app.ActiveDoc;
            }
            if (doc.SketchManager.ActiveSketch != null)
            {
                doc.SketchManager.InsertSketch(true);
            }

            bool prevInputDimVal = false;
            try
            {
                prevInputDimVal = app.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate);
                app.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, false);
            }
            catch { }

            try
            {
                string frontPlaneName; IFeature frontPlane = FindReferencePlane(doc, "Front", out frontPlaneName);
                string topPlaneName; IFeature topPlane = FindReferencePlane(doc, "Top", out topPlaneName);
                string rightPlaneName; IFeature rightPlane = FindReferencePlane(doc, "Right", out rightPlaneName);

                if (frontPlane == null || topPlane == null || rightPlane == null)
                {
                    throw new InvalidOperationException("Standart referans duzlemleri (Front, Top, Right) bulunamadi.");
                }

                // Determine exact 3D unit normals of Top Plane (axial Y direction) and Right Plane
                double[] eAx = GetRefPlaneNormal3D(app, doc, topPlane);    // Unit normal of Top Plane (Impeller Y-axis)
                double[] nRight = GetRefPlaneNormal3D(app, doc, rightPlane); // Unit normal of Right Plane
                double tipOffsetM = MmToMeters(bladeTipPlaneOffsetMm);

                // Construct right-handed radial orthonormal basis (eR1, eR2) in Top Plane:
                // eR1 lies in BOTH Top Plane and Right Plane: eR1 = Normalize(eAx x nRight)
                double[] eR1 = CrossProduct3D(eAx, nRight);
                Normalize3D(eR1);
                // eR2 is perpendicular to Right Plane and lies in Top Plane: eR2 = eAx x eR1
                double[] eR2 = CrossProduct3D(eAx, eR1);
                Normalize3D(eR2);

                // Parametric dimensions in meters
                double rBaseM = MmToMeters(baseDiameterMm / 2.0);       // 65 mm = 0.065 m
                double rNoseM = MmToMeters(noseDiameterMm / 2.0);       // 18 mm = 0.018 m
                double hAxialM = MmToMeters(axialHeightMm);             // 35 mm = 0.035 m
                double tBackM = MmToMeters(backplateThicknessMm);       // 6 mm = 0.006 m
                double rCurveM = MmToMeters(hubCurveRadiusMm);          // 45 mm = 0.045 m
                double rBladeInM = MmToMeters(bladeInletRadiusMm);      // 20 mm = 0.020 m
                double rBladeOutM = MmToMeters(bladeOutletRadiusMm);    // 60 mm = 0.060 m
                double tBladeBaseM = MmToMeters(bladeBaseThicknessMm);  // 3.0 mm = 0.003 m
                double tBladeTipM = MmToMeters(bladeTipThicknessMm);    // 2.0 mm = 0.002 m
                double rBoreM = MmToMeters(boreDiameterMm / 2.0);       // 11 mm = 0.011 m
                double keyHalfWM = MmToMeters(keywayWidthMm / 2.0);     // 3.0 mm = 0.003 m
                double keyTopM = MmToMeters(keywayTotalDepthMm) - rBoreM; // 24.8 - 11 = 13.8 mm = 0.0138 m
                double rRootFilletM = MmToMeters(bladeRootFilletMm);    // 1.5 mm = 0.0015 m
                double rNoseFilletM = MmToMeters(noseFilletMm);          // 3.0 mm = 0.003 m

                var createdModules = new List<Dictionary<string, object>>();

                // =========================================================================
                // STEP 2: Impeller Hub Body (Revolve Boss on Right Plane)
                // =========================================================================
                // Compute exact tangent geometry between hub nose P1(r=18, y=35) and backplate P2(r=65, y=6)
                // Concave arc of radius R = 45 mm is horizontally tangent at P2(r=65, y=6) -> Center C(r=65, y=6+45=51 mm)
                double cArcR = rBaseM;
                double cArcY = tBackM + rCurveM; // 0.051 m
                double dR = rNoseM - cArcR;      // -0.047 m
                double dY = hAxialM - cArcY;     // -0.016 m
                double distCP1 = Math.Sqrt(dR * dR + dY * dY); // sqrt(0.047^2 + 0.016^2) = 0.0496488 m > 0.045 m
                double cosPhi = rCurveM / distCP1;
                double sinPhi = Math.Sqrt(Math.Max(0.0, 1.0 - cosPhi * cosPhi));
                double uR = dR / distCP1;
                double uY = dY / distCP1;
                // Lower-left tangent point T(rT, yT) on the R=45 mm circle:
                double rTanM = cArcR + rCurveM * (uR * cosPhi - uY * sinPhi); // ~32.5164 mm
                double yTanM = cArcY + rCurveM * (uY * cosPhi + uR * sinPhi); // ~19.8582 mm

                // Midpoint on the concave arc between T(rTanM, yTanM) and P2(rBaseM, tBackM) for Create3PointArc
                double angT = Math.Atan2(yTanM - cArcY, rTanM - cArcR);
                double angP2 = -Math.PI / 2.0; // (r=rBaseM, y=tBackM) is directly below C(rBaseM, cArcY)
                double angMid = 0.5 * (angT + angP2);
                double rArcMidM = cArcR + rCurveM * Math.Cos(angMid);
                double yArcMidM = cArcY + rCurveM * Math.Sin(angMid);

                doc.ClearSelection2(true);
                SelectReferencePlane(doc, rightPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;

                ISketch skHub = doc.SketchManager.ActiveSketch as ISketch;

                // Map (r, y) in Right Plane to 2D sketch coordinates via 3D point P = r*eR1 + y*eAx
                Func<double, double, double[]> mapHubPt = (rVal, yVal) =>
                {
                    double[] pt3D = Combine3D(new double[] { 0, 0, 0 }, eR1, rVal, eAx, yVal);
                    return ModelToSketchPoint(app, skHub, pt3D);
                };

                double[] pAxisBotExt = mapHubPt(0.0, -0.005);
                double[] pAxisTopExt = mapHubPt(0.0, hAxialM + 0.005);
                double[] pOrig = mapHubPt(0.0, 0.0);
                double[] pBaseOut = mapHubPt(rBaseM, 0.0);
                double[] pBackRim = mapHubPt(rBaseM, tBackM);
                double[] pArcMid = mapHubPt(rArcMidM, yArcMidM);
                double[] pTan = mapHubPt(rTanM, yTanM);
                double[] pNoseRim = mapHubPt(rNoseM, hAxialM);
                double[] pAxisTop = mapHubPt(0.0, hAxialM);

                // 1. Centerline collinear with the Y-axis (extended slightly so endpoints do not merge with contour vertices)
                doc.SketchManager.CreateCenterLine(
                    pAxisBotExt[0], pAxisBotExt[1], 0.0,
                    pAxisTopExt[0], pAxisTopExt[1], 0.0);

                // 2. Closed cross-section contour of the aerodynamic curved hub
                doc.SketchManager.CreateLine(pOrig[0], pOrig[1], 0.0, pBaseOut[0], pBaseOut[1], 0.0);
                doc.SketchManager.CreateLine(pBaseOut[0], pBaseOut[1], 0.0, pBackRim[0], pBackRim[1], 0.0);
                doc.SketchManager.Create3PointArc(
                    pBackRim[0], pBackRim[1], 0.0,
                    pTan[0], pTan[1], 0.0,
                    pArcMid[0], pArcMid[1], 0.0);
                doc.SketchManager.CreateLine(pTan[0], pTan[1], 0.0, pNoseRim[0], pNoseRim[1], 0.0);
                doc.SketchManager.CreateLine(pNoseRim[0], pNoseRim[1], 0.0, pAxisTop[0], pAxisTop[1], 0.0);
                doc.SketchManager.CreateLine(pAxisTop[0], pAxisTop[1], 0.0, pOrig[0], pOrig[1], 0.0);

                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skHubFeat = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skHubFeat.Select2(false, 0);

                IFeature featHub = doc.FeatureManager.FeatureRevolve2(
                    true, true, false, false, false, false,
                    (int)swEndConditions_e.swEndCondBlind, 0,
                    2.0 * Math.PI, 0.0,
                    false, false, 0.0, 0.0, 0, 0.0, 0.0,
                    true, false, true);

                if (featHub == null)
                {
                    throw new InvalidOperationException("Step 2 (Impeller Hub Revolve Boss) olusturulamadi.");
                }
                try { featHub.Name = "Impeller_Hub_Revolve"; } catch { }
                createdModules.Add(new Dictionary<string, object>
                {
                    { "module", 1 },
                    { "name", featHub.Name },
                    { "type", featHub.GetTypeName2() },
                    { "status", "Basarili" },
                    { "description", string.Format(CultureInfo.InvariantCulture, "Aerodinamik kavisli cark gobegi (Alt Cap={0} mm, Burun Cap={1} mm, Yukseklik={2} mm, Teget R={3} mm)", baseDiameterMm, noseDiameterMm, axialHeightMm, hubCurveRadiusMm) }
                });

                // =========================================================================
                // STEP 3: Construction Plane for Blade Shroud/Tip (RefPlane_Blade_Tip)
                // =========================================================================
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, topPlane);
                IFeature featBladeTipPlane = doc.FeatureManager.InsertRefPlane(8, tipOffsetM, 0, 0.0, 0, 0.0) as IFeature;
                if (featBladeTipPlane == null)
                {
                    throw new InvalidOperationException("Step 3 (RefPlane_Blade_Tip) olusturulamadi.");
                }
                // Verify that RefPlane_Blade_Tip is on the +eAx side (+28 mm, where the hub lies); if on -eAx side, flip with 8 | 256
                double zDist = GetPointDistanceToPlane(app, doc, featBladeTipPlane, Combine3D(new double[] { 0, 0, 0 }, eAx, tipOffsetM, eR1, 0.0));
                if (Math.Abs(zDist) > 0.001)
                {
                    doc.ClearSelection2(true);
                    featBladeTipPlane.Select2(false, 0);
                    doc.Extension.DeleteSelection2(0);
                    doc.ClearSelection2(true);
                    SelectReferencePlane(doc, topPlane);
                    featBladeTipPlane = doc.FeatureManager.InsertRefPlane(8 | 256, tipOffsetM, 0, 0.0, 0, 0.0) as IFeature;
                }
                try { featBladeTipPlane.Name = "RefPlane_Blade_Tip"; } catch { }
                createdModules.Add(new Dictionary<string, object>
                {
                    { "module", 2 },
                    { "name", featBladeTipPlane.Name },
                    { "type", featBladeTipPlane.GetTypeName2() },
                    { "status", "Basarili" },
                    { "description", string.Format(CultureInfo.InvariantCulture, "Kanat ucu referans duzlemi (Ust Duzlem'den +{0} mm ofsetli)", bladeTipPlaneOffsetMm) }
                });

                // =========================================================================
                // STEP 4: Impeller Blade Profiles & 3D Twisted Loft (InsertProtrusionBlend2)
                // =========================================================================
                // Profile 1 on Top Plane (Y = 0): R_in = 20 mm -> R_out = 60 mm, sweep = 50 deg, thickness = 3.0 mm
                double[] lePick3D_Profile1;
                ISketchSegment leSeg_Profile1;
                IFeature skBladeBase = CreateBackwardSweptBladeSketch(
                    app, doc, topPlane, eR1, eR2, eAx,
                    0.0, // axial height Y = 0 mm (embedded in hub base)
                    rBladeInM, rBladeOutM,
                    0.0, bladeBaseSweepDeg,
                    tBladeBaseM,
                    out lePick3D_Profile1,
                    out leSeg_Profile1);
                try { skBladeBase.Name = "Sketch_Blade_Profile1_HubBase"; } catch { }

                // Profile 2 on RefPlane_Blade_Tip (Y = 28 mm): R_in = 20 mm -> R_out = 60 mm, sweep = 65 deg, thickness = 2.0 mm
                double[] lePick3D_Profile2;
                ISketchSegment leSeg_Profile2;
                IFeature skBladeTip = CreateBackwardSweptBladeSketch(
                    app, doc, featBladeTipPlane, eR1, eR2, eAx,
                    tipOffsetM, // axial height Y = 28 mm
                    rBladeInM, rBladeOutM,
                    5.0, bladeTipSweepDeg,
                    tBladeTipM,
                    out lePick3D_Profile2,
                    out leSeg_Profile2);
                try { skBladeTip.Name = "Sketch_Blade_Profile2_ShroudTip"; } catch { }

                // Select Profile 1 and Profile 2 with Mark = 1 at their Leading Edge synchronization points
                doc.ClearSelection2(true);
                ISelectionMgr selMgrLoft = (ISelectionMgr)doc.SelectionManager;
                SelectData sdLoft = (SelectData)selMgrLoft.CreateSelectData();
                sdLoft.Mark = 1;

                bool sel1 = false;
                bool sel2 = false;
                if (leSeg_Profile1 != null && leSeg_Profile2 != null)
                {
                    sel1 = leSeg_Profile1.Select4(false, sdLoft);
                    sel2 = leSeg_Profile2.Select4(true, sdLoft);
                }
                if (!sel1 || !sel2)
                {
                    doc.ClearSelection2(true);
                    skBladeBase.Select2(false, 1);
                    skBladeTip.Select2(true, 1);
                }

                IFeature featBladeLoft = doc.FeatureManager.InsertProtrusionBlend2(
                    false, // Closed
                    true,  // KeepTangency
                    false, // ForceNonRational
                    1.0,   // TessToleranceFactor
                    0,     // StartMatchingType (swTangencyNone)
                    0,     // EndMatchingType (swTangencyNone)
                    1.0,   // StartTangentLength
                    1.0,   // EndTangentLength
                    true,  // StartTangentDir
                    true,  // EndTangentDir
                    false, // IsThinBody
                    0.0,   // Thickness1
                    0.0,   // Thickness2
                    0,     // ThinType
                    true,  // Merge with revolved hub body
                    true,  // UseFeatScope
                    true,  // UseAutoSelect
                    0);    // GuideCurveInfluence

                if (featBladeLoft == null)
                {
                    throw new InvalidOperationException("Step 4 (Impeller Blade Loft Boss) olusturulamadi.");
                }
                try { featBladeLoft.Name = "Loft_Twisted_Impeller_Blade1"; } catch { }
                createdModules.Add(new Dictionary<string, object>
                {
                    { "module", 3 },
                    { "name", featBladeLoft.Name },
                    { "type", featBladeLoft.GetTypeName2() },
                    { "status", "Basarili" },
                    { "description", string.Format(CultureInfo.InvariantCulture, "3B burulmus geriye egimli kanat loftu (R={0}->{1} mm, Supurme={2}->{3} derece, Kalinlik={4}->{5} mm)", bladeInletRadiusMm, bladeOutletRadiusMm, bladeBaseSweepDeg, bladeTipSweepDeg, bladeBaseThicknessMm, bladeTipThicknessMm) }
                });

                // =========================================================================
                // STEP 5: Circular Pattern (5 Blades Equally Spaced over 360 Degrees)
                // =========================================================================
                IFace2 baseCylFace = FindCylindricalFace(doc, rBaseM);
                doc.ClearSelection2(true);
                if (baseCylFace != null)
                {
                    SelectData sdPatAxis = (SelectData)selMgrLoft.CreateSelectData();
                    sdPatAxis.Mark = 1; // Mark 1 = Axis of revolution (outer cylindrical rim face)
                    ((IEntity)baseCylFace).Select4(true, sdPatAxis);
                }
                featBladeLoft.Select2(true, 4); // Mark 4 = Feature to pattern

                IFeature featBladePattern = doc.FeatureManager.FeatureCircularPattern4(
                    bladeCount,
                    2.0 * Math.PI,
                    false,
                    "NULL",
                    false, // GeometryPattern = false first
                    true,  // EqualSpacing = true
                    false);

                if (featBladePattern == null)
                {
                    // Fallback with GeometryPattern = true
                    doc.ClearSelection2(true);
                    if (baseCylFace != null)
                    {
                        SelectData sdPatAxis = (SelectData)selMgrLoft.CreateSelectData();
                        sdPatAxis.Mark = 1;
                        ((IEntity)baseCylFace).Select4(true, sdPatAxis);
                    }
                    featBladeLoft.Select2(true, 4);
                    featBladePattern = doc.FeatureManager.FeatureCircularPattern4(
                        bladeCount,
                        2.0 * Math.PI,
                        false,
                        "NULL",
                        true,
                        true,
                        false);
                }

                if (featBladePattern == null)
                {
                    throw new InvalidOperationException("Step 5 (5x Blade Circular Pattern) olusturulamadi.");
                }
                try { featBladePattern.Name = "CircularPattern_5x_Impeller_Blades"; } catch { }
                createdModules.Add(new Dictionary<string, object>
                {
                    { "module", 4 },
                    { "name", featBladePattern.Name },
                    { "type", featBladePattern.GetTypeName2() },
                    { "status", "Basarili" },
                    { "description", string.Format(CultureInfo.InvariantCulture, "{0} adet esit aralikli (360 derece) santrifuj kanat dairesel cogaltmasi", bladeCount) }
                });

                // =========================================================================
                // STEP 6A: Center Shaft Bore (D = 22 mm) & DIN 6885-1 Keyway (6 mm x 24.8 mm)
                // =========================================================================
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, topPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;

                ISketch skBore = doc.SketchManager.ActiveSketch as ISketch;
                double rJoinM = Math.Sqrt(rBoreM * rBoreM - keyHalfWM * keyHalfWM); // sqrt(11^2 - 3^2) = 10.583005 mm

                Func<double, double, double[]> mapBorePt = (xPlane, zPlane) =>
                {
                    double[] pt3D = Combine3D(new double[] { 0, 0, 0 }, eR1, xPlane, eR2, zPlane);
                    return ModelToSketchPoint(app, skBore, pt3D);
                };

                double[] bCenter = mapBorePt(0.0, 0.0);
                double[] bArcStart = mapBorePt(rJoinM, -keyHalfWM);
                double[] bArcMid = mapBorePt(-rBoreM, 0.0); // Opposite bore edge (-11 mm)
                double[] bArcEnd = mapBorePt(rJoinM, keyHalfWM);
                double[] bKeyTopPos = mapBorePt(keyTopM, keyHalfWM);
                double[] bKeyTopNeg = mapBorePt(keyTopM, -keyHalfWM);

                // Single closed contour for 22 mm Bore + 6x24.8 mm DIN 6885-1 Keyway using Create3PointArc
                doc.SketchManager.Create3PointArc(
                    bArcStart[0], bArcStart[1], 0.0,
                    bArcEnd[0], bArcEnd[1], 0.0,
                    bArcMid[0], bArcMid[1], 0.0);
                doc.SketchManager.CreateLine(bArcEnd[0], bArcEnd[1], 0.0, bKeyTopPos[0], bKeyTopPos[1], 0.0);
                doc.SketchManager.CreateLine(bKeyTopPos[0], bKeyTopPos[1], 0.0, bKeyTopNeg[0], bKeyTopNeg[1], 0.0);
                doc.SketchManager.CreateLine(bKeyTopNeg[0], bKeyTopNeg[1], 0.0, bArcStart[0], bArcStart[1], 0.0);

                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skBoreFeat = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skBoreFeat.Select2(false, 0);

                // Dual-direction Through-All / Blind cut through the full 35 mm axial height
                IFeature featBoreKeyway = doc.FeatureManager.FeatureCut4(
                    false, // Sd = false (both directions from Top Plane Y=0 so it cuts all the way through +35 mm)
                    false,
                    false,
                    (int)swEndConditions_e.swEndCondBlind,
                    (int)swEndConditions_e.swEndCondBlind,
                    hAxialM * 1.5,
                    hAxialM * 1.5,
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false, false,
                    false, true, false, false, false,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false, false);

                if (featBoreKeyway == null)
                {
                    throw new InvalidOperationException("Step 6A (Center Bore & DIN 6885-1 Keyway Cut) olusturulamadi.");
                }
                try { featBoreKeyway.Name = "Center_Bore_22mm_And_DIN6885_Keyway"; } catch { }
                createdModules.Add(new Dictionary<string, object>
                {
                    { "module", 5 },
                    { "name", featBoreKeyway.Name },
                    { "type", featBoreKeyway.GetTypeName2() },
                    { "status", "Basarili" },
                    { "description", string.Format(CultureInfo.InvariantCulture, "Merkez mil deligi (Cap={0} mm) ve DIN 6885-1 kama kanali (Genislik={1} mm, Toplam Derinlik={2} mm)", boreDiameterMm, keywayWidthMm, keywayTotalDepthMm) }
                });

                // =========================================================================
                // STEP 6B: Hub-to-Blade Root Fillet (R = 1.5 mm)
                // =========================================================================
                int rootEdgesSelected = SelectImpellerBladeRootEdges(doc);
                IFeature featRootFillet = null;
                if (rootEdgesSelected > 0)
                {
                    ISimpleFilletFeatureData2 rootFilletData = doc.FeatureManager.CreateDefinition((int)swFeatureNameID_e.swFmFillet) as ISimpleFilletFeatureData2;
                    if (rootFilletData != null)
                    {
                        rootFilletData.Initialize((int)swSimpleFilletType_e.swConstRadiusFillet);
                        rootFilletData.DefaultRadius = rRootFilletM;
                        rootFilletData.PropagateToTangentFaces = true;
                        featRootFillet = doc.FeatureManager.CreateFeature(rootFilletData) as IFeature;
                    }
                }
                if (featRootFillet != null)
                {
                    try { featRootFillet.Name = "Hub_To_Blade_Root_Fillet_1_5mm"; } catch { }
                    createdModules.Add(new Dictionary<string, object>
                    {
                        { "module", 6 },
                        { "name", featRootFillet.Name },
                        { "type", featRootFillet.GetTypeName2() },
                        { "status", "Basarili" },
                        { "edges_filleted", rootEdgesSelected },
                        { "description", string.Format(CultureInfo.InvariantCulture, "5 kanadin kavisli gobek yuzeyiyle birlestigi kok kesisim egrilerinde R={0} mm gecis radusu ({1} kenar)", bladeRootFilletMm, rootEdgesSelected) }
                    });
                }

                // =========================================================================
                // STEP 6C: Nose Rounding (R = 3.0 mm on Top Hub Inlet Tip)
                // =========================================================================
                int noseEdgesSelected = SelectImpellerNoseCircularEdge(doc, eAx, hAxialM, rNoseM);
                IFeature featNoseFillet = null;
                if (noseEdgesSelected > 0)
                {
                    ISimpleFilletFeatureData2 noseFilletData = doc.FeatureManager.CreateDefinition((int)swFeatureNameID_e.swFmFillet) as ISimpleFilletFeatureData2;
                    if (noseFilletData != null)
                    {
                        noseFilletData.Initialize((int)swSimpleFilletType_e.swConstRadiusFillet);
                        noseFilletData.DefaultRadius = rNoseFilletM;
                        noseFilletData.PropagateToTangentFaces = true;
                        featNoseFillet = doc.FeatureManager.CreateFeature(noseFilletData) as IFeature;
                    }
                }
                if (featNoseFillet != null)
                {
                    try { featNoseFillet.Name = "Hub_Nose_Inlet_Fillet_3mm"; } catch { }
                    createdModules.Add(new Dictionary<string, object>
                    {
                        { "module", 7 },
                        { "name", featNoseFillet.Name },
                        { "type", featNoseFillet.GetTypeName2() },
                        { "status", "Basarili" },
                        { "edges_filleted", noseEdgesSelected },
                        { "description", string.Format(CultureInfo.InvariantCulture, "Gobek ust emme gozu (inlet eye) ucunda R={0} mm hidrodinamik yuvarlatma radusu", noseFilletMm) }
                    });
                }

                // Verify rebuild status via EditRebuild3(), ClearSelection2(True), and ViewZoomtofit2()
                doc.EditRebuild3();
                doc.ClearSelection2(true);
                try
                {
                    doc.ShowNamedView2("*Isometric", (int)swStandardViews_e.swIsometricView);
                    doc.ViewZoomtofit2();
                }
                catch { }

                var geometry = GetSolidGeometrySummary(doc);

                var response = new Dictionary<string, object>();
                response["success"] = true;
                response["status"] = "Basarili";
                response["document_title"] = doc.GetTitle();
                response["base_diameter_mm"] = baseDiameterMm;
                response["nose_diameter_mm"] = noseDiameterMm;
                response["axial_height_mm"] = axialHeightMm;
                response["backplate_thickness_mm"] = backplateThicknessMm;
                response["hub_curve_radius_mm"] = hubCurveRadiusMm;
                response["blade_tip_plane_offset_mm"] = bladeTipPlaneOffsetMm;
                response["blade_inlet_radius_mm"] = bladeInletRadiusMm;
                response["blade_outlet_radius_mm"] = bladeOutletRadiusMm;
                response["blade_count"] = bladeCount;
                response["bore_diameter_mm"] = boreDiameterMm;
                response["keyway_width_mm"] = keywayWidthMm;
                response["keyway_total_depth_mm"] = keywayTotalDepthMm;
                response["module_count"] = createdModules.Count;
                response["modules"] = createdModules;
                response["geometry_summary"] = geometry;
                return response;
            }
            finally
            {
                try
                {
                    app.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, prevInputDimVal);
                }
                catch { }
            }
        }

        private IFeature CreateBackwardSweptBladeSketch(
            ISldWorks app,
            IModelDoc2 doc,
            IFeature targetPlane,
            double[] eR1,
            double[] eR2,
            double[] eAx,
            double axialYM,
            double rInM,
            double rOutM,
            double startAngleDeg,
            double sweepAngleDeg,
            double thicknessM,
            out double[] lePick3D,
            out ISketchSegment leSegment)
        {
            doc.ClearSelection2(true);
            SelectReferencePlane(doc, targetPlane);
            doc.SketchManager.InsertSketch(true);
            doc.SketchManager.AddToDB = true;

            ISketch sk = doc.SketchManager.ActiveSketch as ISketch;
            double halfT = thicknessM / 2.0;

            // Evaluate 3 camber points at s = 0 (inlet), s = 0.5 (mid), s = 1 (outlet)
            double[] sVals = new double[] { 0.0, 0.5, 1.0 };
            double[][] camber2D = new double[3][];
            double[][] pMinus2D = new double[3][];
            double[][] pPlus2D = new double[3][];
            double[] tVec0 = null;
            double[] tVec1 = null;

            for (int i = 0; i < 3; i++)
            {
                double s = sVals[i];
                double r = rInM + s * (rOutM - rInM);
                double thetaRad = (startAngleDeg + sweepAngleDeg * Math.Pow(s, 1.10)) * Math.PI / 180.0;

                // Numerical derivative dC/ds for exact tangent and normal vectors in (eR1, eR2) plane
                double ds = 0.001;
                double sA = Math.Max(0.0, s - ds);
                double sB = Math.Min(1.0, s + ds);
                double rA = rInM + sA * (rOutM - rInM);
                double rB = rInM + sB * (rOutM - rInM);
                double thA = (startAngleDeg + sweepAngleDeg * Math.Pow(sA, 1.10)) * Math.PI / 180.0;
                double thB = (startAngleDeg + sweepAngleDeg * Math.Pow(sB, 1.10)) * Math.PI / 180.0;

                double dx = rB * Math.Cos(thB) - rA * Math.Cos(thA);
                double dz = rB * Math.Sin(thB) - rA * Math.Sin(thA);
                double dLen = Math.Sqrt(dx * dx + dz * dz);
                double tx = dx / dLen;
                double tz = dz / dLen;
                // In-plane normal N = (-tz, tx)
                double nx = -tz;
                double nz = tx;

                if (i == 0) tVec0 = new double[] { tx, tz };
                if (i == 2) tVec1 = new double[] { tx, tz };

                double cx = r * Math.Cos(thetaRad);
                double cz = r * Math.Sin(thetaRad);
                camber2D[i] = new double[] { cx, cz };
                pMinus2D[i] = new double[] { cx - halfT * nx, cz - halfT * nz };
                pPlus2D[i] = new double[] { cx + halfT * nx, cz + halfT * nz };
            }

            // Rounded Leading Edge (LE) and Trailing Edge (TE) apex points
            double[] pLEApex2D = new double[] { camber2D[0][0] - halfT * tVec0[0], camber2D[0][1] - halfT * tVec0[1] };
            double[] pTEApex2D = new double[] { camber2D[2][0] + halfT * tVec1[0], camber2D[2][1] + halfT * tVec1[1] };

            Func<double[], double[]> toSk = (pt2D) =>
            {
                double[] pt3D = Combine3D(
                    Combine3D(new double[] { 0, 0, 0 }, eAx, axialYM, eR1, pt2D[0]),
                    eR2, pt2D[1], eAx, 0.0);
                return ModelToSketchPoint(app, sk, pt3D);
            };

            lePick3D = Combine3D(
                Combine3D(new double[] { 0, 0, 0 }, eAx, axialYM, eR1, pLEApex2D[0]),
                eR2, pLEApex2D[1], eAx, 0.0);

            double[] c0 = toSk(camber2D[0]);
            double[] c1 = toSk(camber2D[1]);
            double[] c2 = toSk(camber2D[2]);

            // 1. Curved backward-swept construction centerline (Start=c0, End=c2, Mid=c1)
            ISketchSegment segCenter = doc.SketchManager.Create3PointArc(
                c0[0], c0[1], 0.0,
                c2[0], c2[1], 0.0,
                c1[0], c1[1], 0.0) as ISketchSegment;
            if (segCenter != null)
            {
                segCenter.ConstructionGeometry = true;
            }

            double[] pm0 = toSk(pMinus2D[0]);
            double[] pm1 = toSk(pMinus2D[1]);
            double[] pm2 = toSk(pMinus2D[2]);
            double[] pp0 = toSk(pPlus2D[0]);
            double[] pp1 = toSk(pPlus2D[1]);
            double[] pp2 = toSk(pPlus2D[2]);
            double[] pLE = toSk(pLEApex2D);
            double[] pTE = toSk(pTEApex2D);

            // 2. Closed 4-arc thin-blade hydrofoil contour (Create3PointArc takes Start, End, Mid)
            ISketchSegment segPressure = doc.SketchManager.Create3PointArc(
                pm0[0], pm0[1], 0.0,
                pm2[0], pm2[1], 0.0,
                pm1[0], pm1[1], 0.0) as ISketchSegment;
            doc.SketchManager.Create3PointArc(
                pm2[0], pm2[1], 0.0,
                pp2[0], pp2[1], 0.0,
                pTE[0], pTE[1], 0.0);
            doc.SketchManager.Create3PointArc(
                pp2[0], pp2[1], 0.0,
                pp0[0], pp0[1], 0.0,
                pp1[0], pp1[1], 0.0);
            leSegment = doc.SketchManager.Create3PointArc(
                pp0[0], pp0[1], 0.0,
                pm0[0], pm0[1], 0.0,
                pLE[0], pLE[1], 0.0) as ISketchSegment;

            if (leSegment == null) leSegment = segPressure;

            doc.SketchManager.AddToDB = false;
            doc.SketchManager.InsertSketch(true);

            return FindLastSketchFeature(doc, null);
        }

        private int SelectImpellerBladeRootEdges(IModelDoc2 doc)
        {
            doc.ClearSelection2(true);
            IPartDoc part = doc as IPartDoc;
            if (part == null) return 0;

            object[] bodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            if (bodies == null) return 0;

            ISelectionMgr selMgr = (ISelectionMgr)doc.SelectionManager;
            SelectData selData = (SelectData)selMgr.CreateSelectData();
            selData.Mark = 1;

            int count = 0;
            foreach (object bObj in bodies)
            {
                IBody2 body = bObj as IBody2;
                if (body == null) continue;
                object[] edges = body.GetEdges() as object[];
                if (edges == null) continue;

                foreach (object eObj in edges)
                {
                    IEdge edge = eObj as IEdge;
                    if (edge == null) continue;
                    try
                    {
                        object[] adjFaces = edge.GetTwoAdjacentFaces2() as object[];
                        if (adjFaces == null || adjFaces.Length < 2) continue;

                        IFace2 f1 = adjFaces[0] as IFace2;
                        IFace2 f2 = adjFaces[1] as IFace2;
                        if (f1 == null || f2 == null) continue;

                        ISurface s1 = f1.GetSurface() as ISurface;
                        ISurface s2 = f2.GetSurface() as ISurface;
                        if (s1 == null || s2 == null) continue;

                        bool isHub1 = s1.IsCone() || s1.IsTorus();
                        bool isHub2 = s2.IsCone() || s2.IsTorus();
                        bool isBlade1 = !s1.IsPlane() && !s1.IsCylinder() && !s1.IsCone() && !s1.IsTorus();
                        bool isBlade2 = !s2.IsPlane() && !s2.IsCylinder() && !s2.IsCone() && !s2.IsTorus();

                        if ((isHub1 && isBlade2) || (isHub2 && isBlade1))
                        {
                            if (((IEntity)edge).Select4(true, selData))
                            {
                                count++;
                            }
                        }
                    }
                    catch { }
                }
            }

            return count;
        }

        private int SelectImpellerNoseCircularEdge(IModelDoc2 doc, double[] eAx, double targetAxialYM, double targetRadiusM)
        {
            doc.ClearSelection2(true);
            IPartDoc part = doc as IPartDoc;
            if (part == null) return 0;

            object[] bodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            if (bodies == null) return 0;

            ISelectionMgr selMgr = (ISelectionMgr)doc.SelectionManager;
            SelectData selData = (SelectData)selMgr.CreateSelectData();
            selData.Mark = 1;

            int count = 0;
            foreach (object bObj in bodies)
            {
                IBody2 body = bObj as IBody2;
                if (body == null) continue;
                object[] edges = body.GetEdges() as object[];
                if (edges == null) continue;

                foreach (object eObj in edges)
                {
                    IEdge edge = eObj as IEdge;
                    if (edge == null) continue;
                    try
                    {
                        ICurve curve = edge.GetCurve() as ICurve;
                        if (curve == null || !curve.IsCircle()) continue;

                        double[] cParams = curve.CircleParams as double[];
                        if (cParams == null || cParams.Length < 7) continue;

                        double r = cParams[6];
                        double axialPos = Math.Abs(cParams[0] * eAx[0] + cParams[1] * eAx[1] + cParams[2] * eAx[2]);

                        if (Math.Abs(r - targetRadiusM) < 0.001 && Math.Abs(axialPos - targetAxialYM) < 0.002)
                        {
                            if (((IEntity)edge).Select4(true, selData))
                            {
                                count++;
                            }
                        }
                    }
                    catch { }
                }
            }

            return count;
        }

        private double[] GetRefPlaneNormal3D(ISldWorks app, IModelDoc2 doc, IFeature planeFeat)
        {
            doc.ClearSelection2(true);
            SelectReferencePlane(doc, planeFeat);
            doc.SketchManager.InsertSketch(true);
            ISketch sk = doc.SketchManager.ActiveSketch as ISketch;
            double[] o2 = ModelToSketchPoint(app, sk, new double[] { 0.0, 0.0, 0.0 });
            double[][] axes = new double[][]
            {
                new double[] { 1.0, 0.0, 0.0 },
                new double[] { 0.0, 1.0, 0.0 },
                new double[] { 0.0, 0.0, 1.0 }
            };
            double[] bestNormal = new double[] { 0.0, 1.0, 0.0 };
            double minLen2D = double.MaxValue;
            foreach (double[] ax in axes)
            {
                double[] p2 = ModelToSketchPoint(app, sk, ax);
                double dx = p2[0] - o2[0];
                double dy = p2[1] - o2[1];
                double len2 = dx * dx + dy * dy;
                if (len2 < minLen2D)
                {
                    minLen2D = len2;
                    bestNormal = ax;
                }
            }
            doc.SketchManager.InsertSketch(true);
            IFeature tempSk = FindLastSketchFeature(doc, null);
            if (tempSk != null)
            {
                doc.ClearSelection2(true);
                tempSk.Select2(false, 0);
                doc.Extension.DeleteSelection2(0);
            }
            return bestNormal;
        }

        private double GetPointDistanceToPlane(ISldWorks app, IModelDoc2 doc, IFeature planeFeat, double[] pt3D)
        {
            doc.ClearSelection2(true);
            SelectReferencePlane(doc, planeFeat);
            doc.SketchManager.InsertSketch(true);
            ISketch sk = doc.SketchManager.ActiveSketch as ISketch;
            double zDist = 0.0;
            try
            {
                IMathUtility mathUtil = (IMathUtility)app.GetMathUtility();
                IMathTransform xform = sk.ModelToSketchTransform;
                IMathPoint mp = (IMathPoint)mathUtil.CreatePoint(pt3D);
                IMathPoint skPt = (IMathPoint)mp.MultiplyTransform(xform);
                double[] arr = skPt.ArrayData as double[];
                if (arr != null && arr.Length >= 3)
                {
                    zDist = arr[2];
                }
            }
            catch { }
            doc.SketchManager.InsertSketch(true);
            IFeature tempSk = FindLastSketchFeature(doc, null);
            if (tempSk != null)
            {
                doc.ClearSelection2(true);
                tempSk.Select2(false, 0);
                doc.Extension.DeleteSelection2(0);
            }
            return zDist;
        }

        private static double[] CrossProduct3D(double[] a, double[] b)
        {
            return new double[]
            {
                a[1] * b[2] - a[2] * b[1],
                a[2] * b[0] - a[0] * b[2],
                a[0] * b[1] - a[1] * b[0]
            };
        }

        private static void Normalize3D(double[] v)
        {
            double len = Math.Sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]);
            if (len > 1e-12)
            {
                v[0] /= len;
                v[1] /= len;
                v[2] /= len;
            }
        }

        private static double[] Combine3D(double[] origin, double[] u, double su, double[] v, double sv)
        {
            return new double[]
            {
                origin[0] + su * u[0] + sv * v[0],
                origin[1] + su * u[1] + sv * v[1],
                origin[2] + su * u[2] + sv * v[2]
            };
        }

        // =========================================================================
        // Tool 15: create_conceptual_suv_model
        // (Stylized Low-Poly Conceptual C-Segment SUV Clay Styling Model)
        // =========================================================================
        public Dictionary<string, object> CreateConceptualSuvModel(int livePauseMs = 700)
        {
            Logger.Info("CreateConceptualSuvModel called: C-Segment SUV Clay Styling Model (4400x1800x1620 mm)");

            ISldWorks app = GetConnectedApp(true, true);
            try
            {
                app.Visible = true;
                app.UserControl = true;
            }
            catch { }

            IModelDoc2 doc = (IModelDoc2)app.ActiveDoc;
            if (doc == null || doc.GetType() != (int)swDocumentTypes_e.swDocPART)
            {
                CreatePartDocument(null);
                doc = (IModelDoc2)app.ActiveDoc;
            }
            if (doc.SketchManager.ActiveSketch != null)
            {
                doc.SketchManager.InsertSketch(true);
            }

            bool prevInputDimVal = false;
            try
            {
                prevInputDimVal = app.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate);
                app.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, false);
            }
            catch { }

            try
            {
                string frontPlaneName, topPlaneName, rightPlaneName;
                IFeature frontPlane = FindReferencePlane(doc, "Front", out frontPlaneName);
                IFeature topPlane = FindReferencePlane(doc, "Top", out topPlaneName);
                IFeature rightPlane = FindReferencePlane(doc, "Right", out rightPlaneName);

                if (frontPlane == null || topPlane == null || rightPlane == null)
                {
                    throw new InvalidOperationException("Standart referans duzlemleri (Front, Top, Right) bulunamadi.");
                }

                // Orthonormal vehicle basis:
                // eVert = vertical height axis (Y_car: 0 -> 1620 mm), normal to Top Plane
                // eLat  = lateral width axis (Z_car: -900 -> +900 mm), normal to Right Plane
                // eLong = longitudinal length axis (X_car: 0 -> 4400 mm), lying in both Right Plane and Top Plane
                double[] eVert = GetRefPlaneNormal3D(app, doc, topPlane);
                double[] eLat = GetRefPlaneNormal3D(app, doc, rightPlane);
                double[] eLong = CrossProduct3D(eVert, eLat);
                Normalize3D(eLong);

                var createdModules = new List<Dictionary<string, object>>();

                // Set initial Isometric View so the user can watch the step-by-step build in 3D
                try
                {
                    doc.ShowNamedView2("*Isometric", (int)swStandardViews_e.swIsometricView);
                }
                catch { }

                Func<ISketch, double, double, double, double[]> mapCarPt = (sk, xMm, yMm, zMm) =>
                {
                    double xM = MmToMeters(xMm);
                    double yM = MmToMeters(yMm);
                    double zM = MmToMeters(zMm);
                    double[] pt3D = new double[]
                    {
                        xM * eLong[0] + yM * eVert[0] + zM * eLat[0],
                        xM * eLong[1] + yM * eVert[1] + zM * eLat[1],
                        xM * eLong[2] + yM * eVert[2] + zM * eLat[2]
                    };
                    return ModelToSketchPoint(app, sk, pt3D);
                };

                // =========================================================================
                // STEP 3: Primary Base Feature - Lower Chassis & Beltline (Base_Lower_Chassis)
                // =========================================================================
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, rightPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;

                ISketch skChassis = doc.SketchManager.ActiveSketch as ISketch;
                double[][] chassisPtsMm = new double[][]
                {
                    new double[] { 0.0, 200.0 },
                    new double[] { 0.0, 650.0 },
                    new double[] { 250.0, 900.0 },
                    new double[] { 1100.0, 1050.0 },
                    new double[] { 4100.0, 1100.0 },
                    new double[] { 4400.0, 950.0 },
                    new double[] { 4400.0, 200.0 }
                };

                for (int i = 0; i < chassisPtsMm.Length; i++)
                {
                    int next = (i + 1) % chassisPtsMm.Length;
                    double[] pA = mapCarPt(skChassis, chassisPtsMm[i][0], chassisPtsMm[i][1], 0.0);
                    double[] pB = mapCarPt(skChassis, chassisPtsMm[next][0], chassisPtsMm[next][1], 0.0);
                    doc.SketchManager.CreateLine(pA[0], pA[1], 0.0, pB[0], pB[1], 0.0);
                }

                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skChassisFeat = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skChassisFeat.Select2(false, 0);

                IFeature featChassis = doc.FeatureManager.FeatureExtrusion3(
                    true, false, false,
                    (int)swEndConditions_e.swEndCondMidPlane, 0,
                    MmToMeters(1800.0), 0.0,
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false,
                    true, false, true,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false);

                if (featChassis == null)
                {
                    throw new InvalidOperationException("Step 3 (Base_Lower_Chassis) olusturulamadi.");
                }
                try { featChassis.Name = "Base_Lower_Chassis"; } catch { }
                createdModules.Add(new Dictionary<string, object>
                {
                    { "module", 1 },
                    { "name", featChassis.Name },
                    { "type", featChassis.GetTypeName2() },
                    { "status", "Basarili" },
                    { "description", "Alt sasi, kaput ve omuz cizgisi govdesi (Boy=4400 mm, Genislik=1800 mm Orta Duzlem, Yerden Yukseklik=200 mm)" }
                });
                TriggerLiveVisualRefresh(doc, livePauseMs);

                // =========================================================================
                // STEP 4: Secondary Feature - Greenhouse / Cabin Body (Greenhouse_Cabin_Extrude)
                // =========================================================================
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, rightPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;

                ISketch skCabin = doc.SketchManager.ActiveSketch as ISketch;
                // Zero-thickness prevention: bottom edge extended down to Y = 1040 mm (10 mm inside lower chassis)
                double[][] cabinPtsMm = new double[][]
                {
                    new double[] { 1100.0, 1040.0 },
                    new double[] { 1100.0, 1050.0 },
                    new double[] { 1650.0, 1620.0 },
                    new double[] { 3600.0, 1580.0 },
                    new double[] { 4100.0, 1100.0 },
                    new double[] { 4100.0, 1040.0 }
                };

                for (int i = 0; i < cabinPtsMm.Length; i++)
                {
                    int next = (i + 1) % cabinPtsMm.Length;
                    double[] pA = mapCarPt(skCabin, cabinPtsMm[i][0], cabinPtsMm[i][1], 0.0);
                    double[] pB = mapCarPt(skCabin, cabinPtsMm[next][0], cabinPtsMm[next][1], 0.0);
                    doc.SketchManager.CreateLine(pA[0], pA[1], 0.0, pB[0], pB[1], 0.0);
                }

                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skCabinFeat = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skCabinFeat.Select2(false, 0);

                IFeature featCabin = doc.FeatureManager.FeatureExtrusion3(
                    true, false, false,
                    (int)swEndConditions_e.swEndCondMidPlane, 0,
                    MmToMeters(1500.0), 0.0,
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false,
                    true, false, true, // Merge = true
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false);

                if (featCabin == null)
                {
                    throw new InvalidOperationException("Step 4 (Greenhouse_Cabin_Extrude) olusturulamadi.");
                }
                try { featCabin.Name = "Greenhouse_Cabin_Extrude"; } catch { }
                createdModules.Add(new Dictionary<string, object>
                {
                    { "module", 2 },
                    { "name", featCabin.Name },
                    { "type", featCabin.GetTypeName2() },
                    { "status", "Basarili" },
                    { "description", "Ust kabin (Greenhouse) govdesi (Genislik=1500 mm Orta Duzlem, Tavan Y=1620->1580 mm, 10 mm sasiye gomulu birlesim)" }
                });
                TriggerLiveVisualRefresh(doc, livePauseMs);

                // =========================================================================
                // STEP 5: Wheel Well Cutouts (Wheel_Arches_Cutout)
                // =========================================================================
                // Front axle: (900, 370), Rear axle: (3550, 370), Semicircular arch R = 420 mm
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, rightPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;

                ISketch skArches = doc.SketchManager.ActiveSketch as ISketch;
                double[] axleXs = new double[] { 900.0, 3550.0 };
                double axleY = 370.0;
                double archR = 420.0;

                foreach (double axX in axleXs)
                {
                    double[] pStart = mapCarPt(skArches, axX - archR, axleY, 0.0);
                    double[] pEnd = mapCarPt(skArches, axX + archR, axleY, 0.0);
                    double[] pMid = mapCarPt(skArches, axX, axleY + archR, 0.0);

                    // Semicircular arch (Create3PointArc takes Start, End, Mid) + horizontal diameter chord at Y = 370 mm
                    doc.SketchManager.Create3PointArc(
                        pStart[0], pStart[1], 0.0,
                        pEnd[0], pEnd[1], 0.0,
                        pMid[0], pMid[1], 0.0);
                    doc.SketchManager.CreateLine(
                        pEnd[0], pEnd[1], 0.0,
                        pStart[0], pStart[1], 0.0);
                }

                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skArchesFeat = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skArchesFeat.Select2(false, 0);

                IFeature featArchesCut = doc.FeatureManager.FeatureCut4(
                    true, false, false,
                    (int)swEndConditions_e.swEndCondMidPlane,
                    (int)swEndConditions_e.swEndCondMidPlane,
                    MmToMeters(2000.0), MmToMeters(2000.0),
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false, false,
                    false, true, false, false, false,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false, false);

                if (featArchesCut == null)
                {
                    throw new InvalidOperationException("Step 5 (Wheel_Arches_Cutout) olusturulamadi.");
                }
                try { featArchesCut.Name = "Wheel_Arches_Cutout"; } catch { }
                createdModules.Add(new Dictionary<string, object>
                {
                    { "module", 3 },
                    { "name", featArchesCut.Name },
                    { "type", featArchesCut.GetTypeName2() },
                    { "status", "Basarili" },
                    { "description", "On (X=900 mm) ve Arka (X=3550 mm) yarim daire camurluk davlumbaz bosaltmalari (R=420 mm, Derinlik=2000 mm Orta Duzlem)" }
                });
                TriggerLiveVisualRefresh(doc, livePauseMs);

                // =========================================================================
                // STEP 6: Integrated Solid Wheels (Wheels_Tires_Solid)
                // =========================================================================
                // Outer Tire D = 720 mm (R = 360 mm), Inner Rim Hub D = 480 mm (R = 240 mm)
                // Mid-plane Extrude Depth = 1760 mm (20 mm recessed offset inside 1800 mm fenders), Merge = True
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, rightPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;

                ISketch skWheels = doc.SketchManager.ActiveSketch as ISketch;
                double tireR = MmToMeters(360.0); // D = 720 mm
                double rimR = MmToMeters(240.0);  // D = 480 mm

                foreach (double axX in axleXs)
                {
                    double[] cWheel = mapCarPt(skWheels, axX, axleY, 0.0);
                    // Outer Tire Circle (D = 720 mm, solid contour)
                    doc.SketchManager.CreateCircleByRadius(cWheel[0], cWheel[1], 0.0, tireR);
                    // Inner Rim Hub Reference Circle (D = 480 mm, construction geometry in main wheel sketch so wheel extrudes solid)
                    ISketchSegment segRimRef = doc.SketchManager.CreateCircleByRadius(cWheel[0], cWheel[1], 0.0, rimR) as ISketchSegment;
                    if (segRimRef != null)
                    {
                        segRimRef.ConstructionGeometry = true;
                    }
                }

                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skWheelsFeat = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skWheelsFeat.Select2(false, 0);

                IFeature featWheels = doc.FeatureManager.FeatureExtrusion3(
                    true, false, false,
                    (int)swEndConditions_e.swEndCondMidPlane, 0,
                    MmToMeters(1760.0), 0.0,
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false,
                    true, false, true, // Merge = true (merges cleanly across Y = 200..370 mm chassis band!)
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false);

                if (featWheels == null)
                {
                    throw new InvalidOperationException("Step 6 (Wheels_Tires_Solid) olusturulamadi.");
                }
                try { featWheels.Name = "Wheels_Tires_Solid"; } catch { }

                // Also extrude the stepped Inner Rim Hub (D = 480 mm, Depth = 1790 mm Mid-Plane, Merge = True)
                // so the 480 mm rim hub has a 15 mm step per side for the 5.0 mm x 45 deg rim lip chamfer!
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, rightPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;
                ISketch skRims = doc.SketchManager.ActiveSketch as ISketch;
                foreach (double axX in axleXs)
                {
                    double[] cWheel = mapCarPt(skRims, axX, axleY, 0.0);
                    doc.SketchManager.CreateCircleByRadius(cWheel[0], cWheel[1], 0.0, rimR);
                }
                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);
                IFeature skRimsFeat = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skRimsFeat.Select2(false, 0);
                IFeature featRims = doc.FeatureManager.FeatureExtrusion3(
                    true, false, false,
                    (int)swEndConditions_e.swEndCondMidPlane, 0,
                    MmToMeters(1790.0), 0.0,
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false,
                    true, false, true,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false);
                if (featRims != null)
                {
                    try { featRims.Name = "Wheel_Rim_Hubs_480mm"; } catch { }
                }

                createdModules.Add(new Dictionary<string, object>
                {
                    { "module", 4 },
                    { "name", featWheels.Name },
                    { "type", featWheels.GetTypeName2() },
                    { "status", "Basarili" },
                    { "description", "Entegre on/arka tekerlekler ve jant gobekleri (Lastik Cap=720 mm, Jant Cap=480 mm, Iz Genisligi=1760 mm Orta Duzlem)" }
                });
                TriggerLiveVisualRefresh(doc, livePauseMs);

                // =========================================================================
                // STEP 7: Window Graphic Recesses (Window_Graphic_Recess on Both Flanks)
                // =========================================================================
                // 40 mm inward offset from cabin boundary (DLO) + 30 mm B-pillar and C-pillar divider bridges
                double[][][] dloPanelsMm = new double[][][]
                {
                    // Panel 1: Front Door Window (A-pillar to B-pillar)
                    new double[][]
                    {
                        new double[] { 1196.0, 1091.6 },
                        new double[] { 1670.0, 1580.0 },
                        new double[] { 2335.0, 1565.9 },
                        new double[] { 2335.0, 1110.6 }
                    },
                    // Panel 2: Rear Door Window (B-pillar to C-pillar bridge, 30 mm divider)
                    new double[][]
                    {
                        new double[] { 2365.0, 1111.1 },
                        new double[] { 2365.0, 1565.3 },
                        new double[] { 3235.0, 1547.5 },
                        new double[] { 3235.0, 1125.6 }
                    },
                    // Panel 3: Rear Quarter Window (after 30 mm divider bridge to slanted C-pillar)
                    new double[][]
                    {
                        new double[] { 3265.0, 1126.1 },
                        new double[] { 3265.0, 1546.9 },
                        new double[] { 3580.0, 1540.0 },
                        new double[] { 4000.0, 1138.3 }
                    }
                };

                IFace2 posCabinFace = FindCabinLateralPlanarFace(doc, eLat, +0.750);
                IFace2 negCabinFace = FindCabinLateralPlanarFace(doc, eLat, -0.750);

                IFeature featWindowRecess = null;
                IFace2[] cabinFaces = new IFace2[] { posCabinFace, negCabinFace };
                double[] cabinSigns = new double[] { +1.0, -1.0 };

                for (int sideIdx = 0; sideIdx < 2; sideIdx++)
                {
                    IFace2 sideFace = cabinFaces[sideIdx];
                    if (sideFace == null) continue;

                    doc.ClearSelection2(true);
                    ((IEntity)sideFace).Select4(false, null);
                    doc.SketchManager.InsertSketch(true);
                    doc.SketchManager.AddToDB = true;

                    ISketch skWin = doc.SketchManager.ActiveSketch as ISketch;
                    double zSideMm = cabinSigns[sideIdx] * 750.0;

                    foreach (double[][] panel in dloPanelsMm)
                    {
                        for (int i = 0; i < panel.Length; i++)
                        {
                            int next = (i + 1) % panel.Length;
                            double[] pA = mapCarPt(skWin, panel[i][0], panel[i][1], zSideMm);
                            double[] pB = mapCarPt(skWin, panel[next][0], panel[next][1], zSideMm);
                            doc.SketchManager.CreateLine(pA[0], pA[1], 0.0, pB[0], pB[1], 0.0);
                        }
                    }

                    doc.SketchManager.AddToDB = false;
                    doc.SketchManager.InsertSketch(true);

                    IFeature skWinFeat = FindLastSketchFeature(doc, null);
                    doc.ClearSelection2(true);
                    skWinFeat.Select2(false, 0);

                    IFeature cutWin = doc.FeatureManager.FeatureCut4(
                        true, false, false,
                        (int)swEndConditions_e.swEndCondBlind,
                        (int)swEndConditions_e.swEndCondBlind,
                        MmToMeters(8.0), MmToMeters(8.0),
                        false, false, false, false, 0.0, 0.0,
                        false, false, false, false, false,
                        false, true, false, false, false,
                        (int)swStartConditions_e.swStartSketchPlane, 0.0, false, false);

                    if (cutWin != null)
                    {
                        try
                        {
                            cutWin.Name = sideIdx == 0 ? "Window_Graphic_Recess" : "Window_Graphic_Recess_Left";
                        }
                        catch { }
                        if (featWindowRecess == null) featWindowRecess = cutWin;
                    }
                }

                if (featWindowRecess != null)
                {
                    createdModules.Add(new Dictionary<string, object>
                    {
                        { "module", 5 },
                        { "name", featWindowRecess.Name },
                        { "type", featWindowRecess.GetTypeName2() },
                        { "status", "Basarili" },
                        { "description", "Yan cam (DLO) grafik girintileri (40 mm ic ofset, 30 mm A/B/C sutun ayiricilari, 8 mm derinlik)" }
                    });
                    TriggerLiveVisualRefresh(doc, livePauseMs);
                }

                // =========================================================================
                // STEP 8: Edge Finishing - Controlled Fillets & Chamfers
                // =========================================================================
                // 8A. Hood & Shoulder Blend (R = 35 mm on longitudinal top edges of lower chassis X=250..4100 mm)
                int hoodShoulderEdges = SelectSuvLongitudinalEdges(doc, eLong, eVert, eLat, 0.240, 4.110, 0.890, 1.110, 0.900);
                if (hoodShoulderEdges > 0)
                {
                    IFeature featHoodFillet = ApplyConstantFillet(doc, MmToMeters(35.0));
                    if (featHoodFillet != null)
                    {
                        try { featHoodFillet.Name = "Hood_And_Shoulder_Blend_R35"; } catch { }
                        createdModules.Add(new Dictionary<string, object>
                        {
                            { "module", 6 },
                            { "name", featHoodFillet.Name },
                            { "type", featHoodFillet.GetTypeName2() },
                            { "status", "Basarili" },
                            { "edges_filleted", hoodShoulderEdges },
                            { "description", "Kaput ve omuz cizgisi boyuna kenar yuvarlatmasi (R=35 mm)" }
                        });
                        TriggerLiveVisualRefresh(doc, livePauseMs);
                    }
                }

                // 8B. Roof Blend (R = 25 mm on top lateral roof edges: X = 1650..3600 mm, Y = 1580..1620 mm, |Z| = 750 mm)
                int roofEdges = SelectSuvLongitudinalEdges(doc, eLong, eVert, eLat, 1.600, 3.650, 1.575, 1.630, 0.750);
                if (roofEdges > 0)
                {
                    IFeature featRoofFillet = ApplyConstantFillet(doc, MmToMeters(25.0));
                    if (featRoofFillet != null)
                    {
                        try { featRoofFillet.Name = "Roof_Blend_R25"; } catch { }
                        createdModules.Add(new Dictionary<string, object>
                        {
                            { "module", 7 },
                            { "name", featRoofFillet.Name },
                            { "type", featRoofFillet.GetTypeName2() },
                            { "status", "Basarili" },
                            { "edges_filleted", roofEdges },
                            { "description", "Tavan yan ray kenarlari aerodinamik gecis radusu (R=25 mm)" }
                        });
                        TriggerLiveVisualRefresh(doc, livePauseMs);
                    }
                }

                // 8C. Wheel Arch Lips (R = 12 mm on the 4 curved R = 420 mm wheel arch boundary edges)
                int archEdges = SelectSuvCircularEdgesByRadius(doc, MmToMeters(420.0), 0.005, eLat, 0.700);
                if (archEdges > 0)
                {
                    IFeature featArchFillet = ApplyConstantFillet(doc, MmToMeters(12.0));
                    if (featArchFillet != null)
                    {
                        try { featArchFillet.Name = "Wheel_Arch_Lips_R12"; } catch { }
                        createdModules.Add(new Dictionary<string, object>
                        {
                            { "module", 8 },
                            { "name", featArchFillet.Name },
                            { "type", featArchFillet.GetTypeName2() },
                            { "status", "Basarili" },
                            { "edges_filleted", archEdges },
                            { "description", "Camurluk agzi (4 davlumbaz kemeri) dudak radusu (R=12 mm)" }
                        });
                        TriggerLiveVisualRefresh(doc, livePauseMs);
                    }
                }

                // 8D. Wheel Rim Lip Chamfer (5.0 mm x 45 deg on outer circular rim lip edges of the 4 wheels: R = 240 mm at |lat| = 895 mm)
                int rimEdges = SelectSuvCircularEdgesByRadius(doc, MmToMeters(240.0), 0.005, eLat, 0.890);
                if (rimEdges == 0)
                {
                    rimEdges = SelectSuvCircularEdgesByRadius(doc, MmToMeters(360.0), 0.005, eLat, 0.870);
                }
                if (rimEdges > 0)
                {
                    IFeature featWheelChamfer = doc.FeatureManager.InsertFeatureChamfer(
                        (int)swFeatureChamferOption_e.swFeatureChamferTangentPropagation,
                        (int)swChamferType_e.swChamferAngleDistance,
                        MmToMeters(5.0), Math.PI / 4.0, 0.0, 0.0, 0.0, 0.0);
                    if (featWheelChamfer != null)
                    {
                        try { featWheelChamfer.Name = "Wheel_Rim_Lip_Chamfer_5mm"; } catch { }
                        createdModules.Add(new Dictionary<string, object>
                        {
                            { "module", 9 },
                            { "name", featWheelChamfer.Name },
                            { "type", featWheelChamfer.GetTypeName2() },
                            { "status", "Basarili" },
                            { "edges_chamfered", rimEdges },
                            { "description", "4 tekerlek dis jant dudaklarinda 5.0 mm x 45 derece pah" }
                        });
                        TriggerLiveVisualRefresh(doc, livePauseMs);
                    }
                }

                // =========================================================================
                // STEP 9: Execution Verification & Finalization
                // =========================================================================
                doc.EditRebuild3();
                doc.ClearSelection2(true);
                try
                {
                    doc.ShowNamedView2("*Isometric", (int)swStandardViews_e.swIsometricView);
                    doc.ViewZoomtofit2();
                }
                catch { }

                var geometry = GetSolidGeometrySummary(doc);
                var response = new Dictionary<string, object>();
                response["success"] = true;
                response["status"] = "Basarili";
                response["document_title"] = doc.GetTitle();
                response["overall_length_mm"] = 4400.0;
                response["chassis_width_mm"] = 1800.0;
                response["cabin_width_mm"] = 1500.0;
                response["overall_height_mm"] = 1620.0;
                response["wheelbase_mm"] = 2650.0;
                response["tire_diameter_mm"] = 720.0;
                response["rim_diameter_mm"] = 480.0;
                response["module_count"] = createdModules.Count;
                response["modules"] = createdModules;
                response["geometry_summary"] = geometry;
                return response;
            }
            finally
            {
                try
                {
                    app.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, prevInputDimVal);
                }
                catch { }
            }
        }

        private void TriggerLiveVisualRefresh(IModelDoc2 doc, int sleepMs)
        {
            try
            {
                doc.ClearSelection2(true);
                doc.GraphicsRedraw2();
                doc.ViewZoomtofit2();
                if (sleepMs > 0)
                {
                    System.Threading.Thread.Sleep(sleepMs);
                }
            }
            catch { }
        }

        private IFeature ApplyConstantFillet(IModelDoc2 doc, double radiusM)
        {
            ISimpleFilletFeatureData2 filletData = doc.FeatureManager.CreateDefinition((int)swFeatureNameID_e.swFmFillet) as ISimpleFilletFeatureData2;
            if (filletData == null) return null;
            filletData.Initialize((int)swSimpleFilletType_e.swConstRadiusFillet);
            filletData.DefaultRadius = radiusM;
            filletData.PropagateToTangentFaces = false;
            return doc.FeatureManager.CreateFeature(filletData) as IFeature;
        }

        private IFace2 FindCabinLateralPlanarFace(IModelDoc2 doc, double[] eLat, double targetSignedLatM)
        {
            IPartDoc part = doc as IPartDoc;
            if (part == null) return null;
            object[] bodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            if (bodies == null) return null;

            IFace2 bestFace = null;
            double bestScore = double.MaxValue;

            foreach (object bObj in bodies)
            {
                IBody2 body = bObj as IBody2;
                if (body == null) continue;
                object[] faces = body.GetFaces() as object[];
                if (faces == null) continue;

                foreach (object fObj in faces)
                {
                    IFace2 face = fObj as IFace2;
                    if (face == null) continue;
                    try
                    {
                        ISurface surf = face.GetSurface() as ISurface;
                        if (surf == null || !surf.IsPlane()) continue;

                        double[] box = face.GetBox() as double[];
                        if (box == null || box.Length < 6) continue;
                        double cx = 0.5 * (box[0] + box[3]);
                        double cy = 0.5 * (box[1] + box[4]);
                        double cz = 0.5 * (box[2] + box[5]);

                        double latCoord = cx * eLat[0] + cy * eLat[1] + cz * eLat[2];
                        double diff = Math.Abs(latCoord - targetSignedLatM);
                        if (diff < 0.025 && diff < bestScore)
                        {
                            bestScore = diff;
                            bestFace = face;
                        }
                    }
                    catch { }
                }
            }
            return bestFace;
        }

        private int SelectSuvLongitudinalEdges(
            IModelDoc2 doc,
            double[] eLong,
            double[] eVert,
            double[] eLat,
            double minLongM,
            double maxLongM,
            double minVertM,
            double maxVertM,
            double targetAbsLatM)
        {
            doc.ClearSelection2(true);
            IPartDoc part = doc as IPartDoc;
            if (part == null) return 0;
            object[] bodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            if (bodies == null) return 0;

            ISelectionMgr selMgr = (ISelectionMgr)doc.SelectionManager;
            SelectData selData = (SelectData)selMgr.CreateSelectData();
            selData.Mark = 1;

            int count = 0;
            foreach (object bObj in bodies)
            {
                IBody2 body = bObj as IBody2;
                if (body == null) continue;
                object[] edges = body.GetEdges() as object[];
                if (edges == null) continue;

                foreach (object eObj in edges)
                {
                    IEdge edge = eObj as IEdge;
                    if (edge == null) continue;
                    try
                    {
                        IVertex sv = edge.GetStartVertex() as IVertex;
                        IVertex ev = edge.GetEndVertex() as IVertex;
                        if (sv == null || ev == null) continue;

                        double[] p1 = sv.GetPoint() as double[];
                        double[] p2 = ev.GetPoint() as double[];
                        if (p1 == null || p2 == null) continue;

                        double x1 = p1[0] * eLong[0] + p1[1] * eLong[1] + p1[2] * eLong[2];
                        double y1 = p1[0] * eVert[0] + p1[1] * eVert[1] + p1[2] * eVert[2];
                        double z1 = Math.Abs(p1[0] * eLat[0] + p1[1] * eLat[1] + p1[2] * eLat[2]);

                        double x2 = p2[0] * eLong[0] + p2[1] * eLong[1] + p2[2] * eLong[2];
                        double y2 = p2[0] * eVert[0] + p2[1] * eVert[1] + p2[2] * eVert[2];
                        double z2 = Math.Abs(p2[0] * eLat[0] + p2[1] * eLat[1] + p2[2] * eLat[2]);

                        double dLong = Math.Abs(x2 - x1);
                        if (dLong > 0.35 &&
                            Math.Abs(z1 - targetAbsLatM) < 0.015 &&
                            Math.Abs(z2 - targetAbsLatM) < 0.015 &&
                            x1 >= minLongM && x1 <= maxLongM &&
                            x2 >= minLongM && x2 <= maxLongM &&
                            y1 >= minVertM && y1 <= maxVertM &&
                            y2 >= minVertM && y2 <= maxVertM)
                        {
                            if (((IEntity)edge).Select4(true, selData))
                            {
                                count++;
                            }
                        }
                    }
                    catch { }
                }
            }
            return count;
        }

        // =====================================================================
        // 13. Create 1:1 Scale B-Rep CAD Model of 2020 SEAT Ateca (5FP) Cabin & Interior
        //     Reverse-Engineered from 2020_seat_ateca_5fp.SLDPRT (Scale = 3.020677x -> Width 1841 mm)
        // =====================================================================
        public Dictionary<string, object> CreateSeatAteca5FpCadModel(int livePauseMs = 400)
        {
            Logger.Info("CreateSeatAteca5FpCadModel called: 1:1 B-Rep CAD Reconstruction (1841x1502x3606 mm)");

            ISldWorks app = GetConnectedApp(true, true);
            try { app.Visible = true; app.UserControl = true; } catch { }

            IModelDoc2 doc = (IModelDoc2)app.ActiveDoc;
            if (doc == null || doc.GetType() != (int)swDocumentTypes_e.swDocPART)
            {
                CreatePartDocument(null);
                doc = (IModelDoc2)app.ActiveDoc;
            }
            else
            {
                var existingGeo = GetSolidGeometrySummary(doc);
                int bodyCount = existingGeo.ContainsKey("solid_body_count") ? Convert.ToInt32(existingGeo["solid_body_count"]) : 0;
                if (bodyCount > 0 || !string.IsNullOrEmpty(doc.GetPathName()))
                {
                    CreatePartDocument(null);
                    doc = (IModelDoc2)app.ActiveDoc;
                }
            }

            if (doc.SketchManager.ActiveSketch != null)
            {
                doc.SketchManager.InsertSketch(true);
            }

            try
            {
                doc.SetUserPreferenceIntegerValue(
                    (int)swUserPreferenceIntegerValue_e.swUnitsLinear,
                    (int)swLengthUnit_e.swMM);
            }
            catch { }

            bool prevInputDimVal = false;
            try
            {
                prevInputDimVal = app.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate);
                app.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, false);
            }
            catch { }

            var createdModules = new List<Dictionary<string, object>>();

            try
            {
                string frontPlaneName, topPlaneName, rightPlaneName;
                IFeature frontPlane = FindReferencePlane(doc, "Front", out frontPlaneName); // Z = 0 (XY plane)
                IFeature topPlane = FindReferencePlane(doc, "Top", out topPlaneName);       // Y = 0 (XZ plane)
                IFeature rightPlane = FindReferencePlane(doc, "Right", out rightPlaneName); // X = 0 (YZ plane)

                double[] eVert = GetRefPlaneNormal3D(app, doc, topPlane);
                double[] eLat = GetRefPlaneNormal3D(app, doc, rightPlane);
                double[] eLong = CrossProduct3D(eVert, eLat);
                Normalize3D(eLong);

                try { doc.ShowNamedView2("*Isometric", (int)swStandardViews_e.swIsometricView); } catch { }

                Func<ISketch, double, double, double, double[]> mapWorldPt = (ISketch s, double latMm, double vertMm, double longMm) =>
                {
                    double latM = MmToMeters(latMm);
                    double vertM = MmToMeters(vertMm);
                    double longM = MmToMeters(longMm);
                    double[] pt3D = new double[]
                    {
                        latM * eLat[0] + vertM * eVert[0] + longM * eLong[0],
                        latM * eLat[1] + vertM * eVert[1] + longM * eLong[1],
                        latM * eLat[2] + vertM * eVert[2] + longM * eLong[2]
                    };
                    return ModelToSketchPoint(app, s, pt3D);
                };

                Action<ISketch, double[][]> drawClosedPolygonWorld = (ISketch s, double[][] ptsWorldMm) =>
                {
                    int n = ptsWorldMm.Length;
                    double[][] skPts = new double[n][];
                    double[] radiiM = new double[n];
                    for (int i = 0; i < n; i++)
                    {
                        skPts[i] = mapWorldPt(s, ptsWorldMm[i][0], ptsWorldMm[i][1], ptsWorldMm[i][2]);
                        radiiM[i] = (ptsWorldMm[i].Length >= 4 && ptsWorldMm[i][3] > 0.5)
                            ? MmToMeters(ptsWorldMm[i][3])
                            : 0.0;
                    }

                    int unusedLines;
                    int unusedArcs;
                    DrawAnalyticalSketchContour2D(doc, skPts, radiiM, true, 0.0005, 0.001, out unusedLines, out unusedArcs);
                };

                Action<IFeature, double[]> applyFeatureFaceMaterial = (IFeature feat, double[] matProps) =>
                {
                    if (feat == null || matProps == null) return;
                    try
                    {
                        object[] faces = feat.GetFaces() as object[];
                        if (faces != null)
                        {
                            foreach (object fObj in faces)
                            {
                                IFace2 face = fObj as IFace2;
                                if (face != null)
                                {
                                    try { face.MaterialPropertyValues = matProps; } catch { }
                                }
                            }
                        }
                    }
                    catch { }
                };

                double[] glassMaterial = new double[] { 0.62, 0.86, 0.96, 0.45, 0.60, 0.92, 0.88, 0.68, 0.05 };
                double[] bodyMetallicMaterial = new double[] { 0.80, 0.82, 0.85, 0.35, 0.70, 0.65, 0.55, 0.0, 0.0 };
                double[] seatUpholsteryMaterial = new double[] { 0.28, 0.30, 0.34, 0.30, 0.65, 0.25, 0.25, 0.0, 0.0 };
                double[] dashboardMaterial = new double[] { 0.22, 0.24, 0.27, 0.30, 0.60, 0.35, 0.30, 0.0, 0.0 };
                double[] hvacVentAccentMaterial = new double[] { 0.35, 0.75, 0.92, 0.40, 0.70, 0.80, 0.70, 0.0, 0.05 };

                // =========================================================================
                // MODULE 1: 1:1 Monocoque Cabin Outer Body (Ateca_Monocoque_Outer_Body)
                // Exact Dimensions Preserved:
                //   Width  (X): [-920.5, +920.5] = 1841.0 mm
                //   Height (Y): [0.0, +1502.0]   = 1502.0 mm
                //   Length (Z): [-2289.7, +1316.0] = 3605.7 mm
                // Smooth Tangent Arc Silhouette (No sharp boxy creases!)
                // =========================================================================
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, rightPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;

                ISketch skOuter = doc.SketchManager.ActiveSketch as ISketch;
                double[][] outerProfileYZ = new double[][]
                {
                    new double[] { 0.0,    0.0,  1120.0,  55.0 }, // Front rocker sill bottom corner
                    new double[] { 0.0,   75.0,  1252.0,  15.0 }, // Front lower firewall step base
                    new double[] { 0.0,   75.0,  1316.0,  18.0 }, // Front central apron nose bottom (Z = +1316.0 mm exact)
                    new double[] { 0.0,  340.0,  1316.0,  18.0 }, // Front central apron nose top (Z = +1316.0 mm exact)
                    new double[] { 0.0,  390.0,  1252.0,  35.0 }, // Front firewall step upper
                    new double[] { 0.0,  780.0,  1252.0,  55.0 }, // Front cowl nose rounded
                    new double[] { 0.0,  825.0,  1165.0,  90.0 }, // Windshield cowl base
                    new double[] { 0.0, 1240.0,   620.0, 220.0 }, // Smooth Windshield A-pillar curve
                    new double[] { 0.0, 1465.0,   210.0, 240.0 }, // Smooth Windshield header / front roof crown
                    new double[] { 0.0, 1502.0,  -160.0,  80.0 }, // Roof apex front (Y = +1502.0 mm exact)
                    new double[] { 0.0, 1502.0,  -440.0, 160.0 }, // Roof apex rear  (Y = +1502.0 mm exact)
                    new double[] { 0.0, 1488.0, -1020.0, 260.0 }, // Rear roof crown smooth curve
                    new double[] { 0.0, 1435.0, -1620.0, 120.0 }, // Rear roof spoiler leading curve
                    new double[] { 0.0, 1380.0, -1830.0,  65.0 }, // Rear roof spoiler lip
                    new double[] { 0.0, 1040.0, -2240.0, 110.0 }, // Slanted D-pillar / upper tailgate
                    new double[] { 0.0,  940.0, -2289.7,  55.0 }, // Rear tailgate beltline corner (Z = -2289.7 mm exact)
                    new double[] { 0.0,  210.0, -2289.7,  55.0 }, // Rear quarter trailing bottom  (Z = -2289.7 mm exact)
                    new double[] { 0.0,    0.0, -2140.0,  90.0 }  // Rear lower baseline           (Y = 0.0 mm exact)
                };
                drawClosedPolygonWorld(skOuter, outerProfileYZ);

                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skOuterFeat = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skOuterFeat.Select2(false, 0);

                IFeature featOuter = doc.FeatureManager.FeatureExtrusion3(
                    true, false, false,
                    (int)swEndConditions_e.swEndCondMidPlane, 0,
                    MmToMeters(1841.0), 0.0,
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false,
                    true, false, true,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false);

                if (featOuter == null)
                {
                    throw new InvalidOperationException("Modul 1 (Ateca_Monocoque_Outer_Body) olusturulamadi.");
                }
                try { featOuter.Name = "Ateca_Monocoque_Outer_Body"; } catch { }
                applyFeatureFaceMaterial(featOuter, bodyMetallicMaterial);
                createdModules.Add(new Dictionary<string, object>
                {
                    { "module", 1 },
                    { "name", featOuter.Name },
                    { "type", featOuter.GetTypeName2() },
                    { "status", "Basarili" },
                    { "description", "1:1 SEAT Ateca 5FP yumusak hatli monokok dis kabin govdesi (1841.0 x 1502.0 x 3605.7 mm)" }
                });
                TriggerLiveVisualRefresh(doc, livePauseMs);

                // =========================================================================
                // MODULE 2: Smooth Rear Wheel Arch Cutouts & Organic Tumblehome / Plan Curves
                // =========================================================================
                // 2A. Smooth Rear Wheel Arch Cutout (eliminates sharp rear spike!)
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, rightPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;

                ISketch skArch = doc.SketchManager.ActiveSketch as ISketch;
                double[][] rearArchYZ = new double[][]
                {
                    new double[] { 0.0,  -40.0,  -910.0,   0.0 },
                    new double[] { 0.0,  425.0, -1150.0, 210.0 },
                    new double[] { 0.0,  465.0, -1420.0, 240.0 },
                    new double[] { 0.0,  450.0, -1760.0, 210.0 },
                    new double[] { 0.0,  185.0, -2140.0, 120.0 },
                    new double[] { 0.0,  185.0, -2330.0,   0.0 },
                    new double[] { 0.0,  -40.0, -2330.0,   0.0 }
                };
                drawClosedPolygonWorld(skArch, rearArchYZ);

                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skArchFeat = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skArchFeat.Select2(false, 0);

                IFeature featArchCut = doc.FeatureManager.FeatureCut4(
                    true, false, false,
                    (int)swEndConditions_e.swEndCondMidPlane,
                    (int)swEndConditions_e.swEndCondMidPlane,
                    MmToMeters(2000.0), MmToMeters(2000.0),
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false, false,
                    false, true, false, false, false,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false, false);

                if (featArchCut == null)
                {
                    throw new InvalidOperationException("Modul 2A (Ateca_Rear_Wheel_Arch_Cutout) olusturulamadi.");
                }
                try { featArchCut.Name = "Ateca_Rear_Wheel_Arch_Cutout"; } catch { }
                applyFeatureFaceMaterial(featArchCut, bodyMetallicMaterial);

                // 2B. Smoothly Curved Greenhouse Tumblehome & Lower Rocker Tuck (on Front Plane Z=0)
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, frontPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;

                ISketch skTumble = doc.SketchManager.ActiveSketch as ISketch;
                foreach (double signX in new double[] { -1.0, 1.0 })
                {
                    // Smooth curved upper greenhouse tumblehome with tangent arc transition at beltline & roof crown
                    double[][] upperTumbleXY = new double[][]
                    {
                        new double[] { signX * 920.5,  770.0, 0.0,   0.0 },
                        new double[] { signX * 965.0,  770.0, 0.0,   0.0 },
                        new double[] { signX * 965.0, 1550.0, 0.0,   0.0 },
                        new double[] { signX * 640.0, 1550.0, 0.0,   0.0 },
                        new double[] { signX * 640.0, 1498.0, 0.0, 120.0 },
                        new double[] { signX * 745.0, 1435.0, 0.0, 220.0 },
                        new double[] { signX * 920.5,  860.0, 0.0, 180.0 }
                    };
                    drawClosedPolygonWorld(skTumble, upperTumbleXY);

                    // Smooth curved lower rocker sill tuck
                    double[][] lowerRockerXY = new double[][]
                    {
                        new double[] { signX * 860.0,  -25.0, 0.0,   0.0 },
                        new double[] { signX * 965.0,  -25.0, 0.0,   0.0 },
                        new double[] { signX * 965.0,  210.0, 0.0,   0.0 },
                        new double[] { signX * 920.5,  210.0, 0.0, 110.0 }
                    };
                    drawClosedPolygonWorld(skTumble, lowerRockerXY);
                }

                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skTumbleFeat = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skTumbleFeat.Select2(false, 0);

                IFeature featTumbleCut = doc.FeatureManager.FeatureCut4(
                    true, false, false,
                    (int)swEndConditions_e.swEndCondMidPlane,
                    (int)swEndConditions_e.swEndCondMidPlane,
                    MmToMeters(5000.0), MmToMeters(5000.0),
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false, false,
                    false, true, false, false, false,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false, false);

                if (featTumbleCut != null)
                {
                    try { featTumbleCut.Name = "Ateca_Greenhouse_Tumblehome"; } catch { }
                    applyFeatureFaceMaterial(featTumbleCut, bodyMetallicMaterial);
                }

                // 2C. Smooth Plan-View Front Nose Taper, Central Nose Tab & Rear Quarter Taper (on Top Plane Y=0)
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, topPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;

                ISketch skPlan = doc.SketchManager.ActiveSketch as ISketch;
                foreach (double signX in new double[] { -1.0, 1.0 })
                {
                    double[][] frontCornerXZ = new double[][]
                    {
                        new double[] { signX * 125.0, 0.0, 1335.0,   0.0 },
                        new double[] { signX * 125.0, 0.0, 1252.0,  25.0 },
                        new double[] { signX * 735.0, 0.0, 1210.0, 210.0 },
                        new double[] { signX * 955.0, 0.0,  900.0,   0.0 },
                        new double[] { signX * 955.0, 0.0, 1335.0,   0.0 }
                    };
                    drawClosedPolygonWorld(skPlan, frontCornerXZ);

                    double[][] rearCornerXZ = new double[][]
                    {
                        new double[] { signX * 700.0, 0.0, -2315.0,   0.0 },
                        new double[] { signX * 815.0, 0.0, -2210.0, 240.0 },
                        new double[] { signX * 955.0, 0.0, -1760.0,   0.0 },
                        new double[] { signX * 955.0, 0.0, -2315.0,   0.0 }
                    };
                    drawClosedPolygonWorld(skPlan, rearCornerXZ);
                }

                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skPlanFeat = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skPlanFeat.Select2(false, 0);

                IFeature featPlanCut = doc.FeatureManager.FeatureCut4(
                    true, false, false,
                    (int)swEndConditions_e.swEndCondMidPlane,
                    (int)swEndConditions_e.swEndCondMidPlane,
                    MmToMeters(4000.0), MmToMeters(4000.0),
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false, false,
                    false, true, false, false, false,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false, false);

                if (featPlanCut != null)
                {
                    try { featPlanCut.Name = "Ateca_Plan_Aerodynamic_Taper"; } catch { }
                    applyFeatureFaceMaterial(featPlanCut, bodyMetallicMaterial);
                }

                createdModules.Add(new Dictionary<string, object>
                {
                    { "module", 2 },
                    { "name", featArchCut.Name },
                    { "type", featArchCut.GetTypeName2() },
                    { "status", "Basarili" },
                    { "description", "Yumusak kavisli arka camurluk kemeri, kavisli omuz/tavan gecisi ve aerodinamik on/arka kose formlari" }
                });
                TriggerLiveVisualRefresh(doc, livePauseMs);

                // =========================================================================
                // MODULE 3: Passenger Cabin Interior Tub Cavity (Ateca_Interior_Cabin_Tub_Cavity)
                // Hollows out the interior passenger compartment (X in [-670, +670] mm = 1340 mm)
                // =========================================================================
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, rightPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;

                ISketch skCavity = doc.SketchManager.ActiveSketch as ISketch;
                double[][] cavityProfileYZ = new double[][]
                {
                    new double[] { 0.0,  140.0,   760.0,  45.0 },
                    new double[] { 0.0,  460.0,   760.0,  60.0 },
                    new double[] { 0.0,  805.0,  1090.0,  70.0 },
                    new double[] { 0.0, 1185.0,   600.0, 180.0 },
                    new double[] { 0.0, 1380.0,   220.0, 180.0 },
                    new double[] { 0.0, 1425.0,  -280.0, 220.0 },
                    new double[] { 0.0, 1418.0,  -950.0, 200.0 },
                    new double[] { 0.0, 1365.0, -1580.0, 110.0 },
                    new double[] { 0.0,  980.0, -2120.0,  80.0 },
                    new double[] { 0.0,  505.0, -2060.0,  60.0 },
                    new double[] { 0.0,  505.0, -1060.0,  50.0 },
                    new double[] { 0.0,  140.0,  -980.0,  50.0 }
                };
                drawClosedPolygonWorld(skCavity, cavityProfileYZ);

                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skCavityFeat = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skCavityFeat.Select2(false, 0);

                IFeature featCavityCut = doc.FeatureManager.FeatureCut4(
                    true, false, false,
                    (int)swEndConditions_e.swEndCondMidPlane,
                    (int)swEndConditions_e.swEndCondMidPlane,
                    MmToMeters(1340.0), MmToMeters(1340.0),
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false, false,
                    false, true, false, false, false,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false, false);

                if (featCavityCut == null)
                {
                    throw new InvalidOperationException("Modul 3 (Ateca_Interior_Cabin_Tub_Cavity) olusturulamadi.");
                }
                try { featCavityCut.Name = "Ateca_Interior_Cabin_Tub_Cavity"; } catch { }
                createdModules.Add(new Dictionary<string, object>
                {
                    { "module", 3 },
                    { "name", featCavityCut.Name },
                    { "type", featCavityCut.GetTypeName2() },
                    { "status", "Basarili" },
                    { "description", "Yolcu kabini ic yasam alani bosaltmasi (Ic Genislik=1340 mm, Taban=140 mm, Bagaj Kademesi=505 mm)" }
                });
                TriggerLiveVisualRefresh(doc, livePauseMs);

                // =========================================================================
                // MODULE 4: Smooth Windows (6x Side DLO + Windshield + Rear Tailgate) & Installed Glass
                // =========================================================================
                // 4A. 6x Side Window Openings with Smooth Rounded DLO Corners
                double[][] winFrontYZ = new double[][]
                {
                    new double[] { 0.0,  840.0,  890.0,  30.0 },
                    new double[] { 0.0, 1155.0,  575.0, 140.0 },
                    new double[] { 0.0, 1345.0,  210.0, 140.0 },
                    new double[] { 0.0, 1380.0,  -95.0,  32.0 },
                    new double[] { 0.0,  865.0, -135.0,  32.0 }
                };
                double[][] winRearYZ = new double[][]
                {
                    new double[] { 0.0,  870.0,  -235.0, 32.0 },
                    new double[] { 0.0, 1380.0,  -195.0, 32.0 },
                    new double[] { 0.0, 1372.0,  -960.0, 45.0 },
                    new double[] { 0.0,  905.0, -1115.0, 35.0 }
                };
                double[][] winOperaYZ = new double[][]
                {
                    new double[] { 0.0, 1355.0, -1160.0, 30.0 },
                    new double[] { 0.0, 1315.0, -1480.0, 35.0 },
                    new double[] { 0.0, 1185.0, -1590.0, 30.0 },
                    new double[] { 0.0, 1005.0, -1345.0, 35.0 }
                };

                doc.ClearSelection2(true);
                SelectReferencePlane(doc, rightPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;

                ISketch skSideWin = doc.SketchManager.ActiveSketch as ISketch;
                drawClosedPolygonWorld(skSideWin, winFrontYZ);
                drawClosedPolygonWorld(skSideWin, winRearYZ);
                drawClosedPolygonWorld(skSideWin, winOperaYZ);

                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skSideWinFeat = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skSideWinFeat.Select2(false, 0);

                IFeature featSideWinCut = doc.FeatureManager.FeatureCut4(
                    true, false, false,
                    (int)swEndConditions_e.swEndCondMidPlane,
                    (int)swEndConditions_e.swEndCondMidPlane,
                    MmToMeters(2000.0), MmToMeters(2000.0),
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false, false,
                    false, true, false, false, false,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false, false);

                if (featSideWinCut == null)
                {
                    throw new InvalidOperationException("Modul 4A (Ateca_Side_Windows_DLO) olusturulamadi.");
                }
                try { featSideWinCut.Name = "Ateca_Side_Windows_6x_DLO"; } catch { }

                // Install 6x Side Window Glass Panels (|X| in [725, 740] mm = 15 mm thick recessed B-Rep glass)
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, rightPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;
                ISketch skSideGlassBoss = doc.SketchManager.ActiveSketch as ISketch;
                drawClosedPolygonWorld(skSideGlassBoss, winFrontYZ);
                drawClosedPolygonWorld(skSideGlassBoss, winRearYZ);
                drawClosedPolygonWorld(skSideGlassBoss, winOperaYZ);
                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skSideGlassBossFeat = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skSideGlassBossFeat.Select2(false, 0);
                IFeature featSideGlassBoss = doc.FeatureManager.FeatureExtrusion3(
                    true, false, false,
                    (int)swEndConditions_e.swEndCondMidPlane, 0,
                    MmToMeters(1480.0), 0.0, // |X| <= 740 mm
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false,
                    true, false, true,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false);
                if (featSideGlassBoss != null)
                {
                    try { featSideGlassBoss.Name = "Ateca_Side_Windows_Glass_Panels"; } catch { }
                    applyFeatureFaceMaterial(featSideGlassBoss, glassMaterial);

                    doc.ClearSelection2(true);
                    SelectReferencePlane(doc, rightPlane);
                    doc.SketchManager.InsertSketch(true);
                    doc.SketchManager.AddToDB = true;
                    ISketch skSideGlassInCut = doc.SketchManager.ActiveSketch as ISketch;
                    drawClosedPolygonWorld(skSideGlassInCut, winFrontYZ);
                    drawClosedPolygonWorld(skSideGlassInCut, winRearYZ);
                    drawClosedPolygonWorld(skSideGlassInCut, winOperaYZ);
                    doc.SketchManager.AddToDB = false;
                    doc.SketchManager.InsertSketch(true);

                    IFeature skSideGlassInCutFeat = FindLastSketchFeature(doc, null);
                    doc.ClearSelection2(true);
                    skSideGlassInCutFeat.Select2(false, 0);
                    IFeature featSideGlassInCut = doc.FeatureManager.FeatureCut4(
                        true, false, false,
                        (int)swEndConditions_e.swEndCondMidPlane,
                        (int)swEndConditions_e.swEndCondMidPlane,
                        MmToMeters(1450.0), MmToMeters(1450.0), // |X| <= 725 mm -> leaves 15 mm glass walls!
                        false, false, false, false, 0.0, 0.0,
                        false, false, false, false, false,
                        false, true, false, false, false,
                        (int)swStartConditions_e.swStartSketchPlane, 0.0, false, false);
                    if (featSideGlassInCut != null)
                    {
                        try { featSideGlassInCut.Name = "Ateca_Side_Windows_Inner_Recess"; } catch { }
                        applyFeatureFaceMaterial(featSideGlassInCut, glassMaterial);
                    }
                }

                // 4B. Front Windshield & Rear Tailgate Glass Openings + Installed Glass Panels
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, rightPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;

                ISketch skWindshield = doc.SketchManager.ActiveSketch as ISketch;
                double[][] frontWindshieldYZ = new double[][]
                {
                    new double[] { 0.0,  830.0, 1240.0, 30.0 },
                    new double[] { 0.0, 1380.0,  460.0, 30.0 },
                    new double[] { 0.0, 1380.0,  210.0, 30.0 },
                    new double[] { 0.0,  830.0,  960.0, 30.0 }
                };
                drawClosedPolygonWorld(skWindshield, frontWindshieldYZ);

                double[][] rearGlassYZ = new double[][]
                {
                    new double[] { 0.0, 1030.0, -1980.0, 30.0 },
                    new double[] { 0.0, 1350.0, -1650.0, 30.0 },
                    new double[] { 0.0, 1350.0, -2020.0, 30.0 },
                    new double[] { 0.0, 1030.0, -2310.0, 30.0 }
                };
                drawClosedPolygonWorld(skWindshield, rearGlassYZ);

                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skWindshieldFeat = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skWindshieldFeat.Select2(false, 0);

                IFeature featWindshieldCut = doc.FeatureManager.FeatureCut4(
                    true, false, false,
                    (int)swEndConditions_e.swEndCondMidPlane,
                    (int)swEndConditions_e.swEndCondMidPlane,
                    MmToMeters(1220.0), MmToMeters(1220.0),
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false, false,
                    false, true, false, false, false,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false, false);

                if (featWindshieldCut == null)
                {
                    throw new InvalidOperationException("Modul 4B (Ateca_Windshield_And_Rear_Glass) olusturulamadi.");
                }
                try { featWindshieldCut.Name = "Ateca_Windshield_And_Rear_Glass_Frame"; } catch { }

                // Install Front Windshield Glass & Rear Tailgate Glass Panels (14 mm thick recessed B-Rep glass, Width = 1250 mm)
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, rightPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;
                ISketch skFrRrGlass = doc.SketchManager.ActiveSketch as ISketch;
                double[][] frontWindshieldGlassYZ = new double[][]
                {
                    new double[] { 0.0,  812.0, 1148.0, 8.0 },
                    new double[] { 0.0, 1405.0,  280.0, 8.0 },
                    new double[] { 0.0, 1391.0,  265.0, 8.0 },
                    new double[] { 0.0,  798.0, 1133.0, 8.0 }
                };
                drawClosedPolygonWorld(skFrRrGlass, frontWindshieldGlassYZ);

                double[][] rearTailgateGlassYZ = new double[][]
                {
                    new double[] { 0.0, 1015.0, -2195.0, 8.0 },
                    new double[] { 0.0, 1365.0, -1815.0, 8.0 },
                    new double[] { 0.0, 1352.0, -1798.0, 8.0 },
                    new double[] { 0.0, 1002.0, -2178.0, 8.0 }
                };
                drawClosedPolygonWorld(skFrRrGlass, rearTailgateGlassYZ);
                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skFrRrGlassFeat = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skFrRrGlassFeat.Select2(false, 0);
                IFeature featFrRrGlass = doc.FeatureManager.FeatureExtrusion3(
                    true, false, false,
                    (int)swEndConditions_e.swEndCondMidPlane, 0,
                    MmToMeters(1250.0), 0.0, // |X| <= 625 mm (embeds 15 mm into A/D pillars)
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false,
                    true, false, true,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false);
                if (featFrRrGlass != null)
                {
                    try { featFrRrGlass.Name = "Ateca_Windshield_And_Rear_Glass_Panels"; } catch { }
                    applyFeatureFaceMaterial(featFrRrGlass, glassMaterial);
                }

                createdModules.Add(new Dictionary<string, object>
                {
                    { "module", 4 },
                    { "name", "Ateca_Windshield_And_Side_Glass_Panels" },
                    { "type", featSideWinCut.GetTypeName2() },
                    { "status", "Basarili" },
                    { "description", "On cam (Windshield), 6x yan kapi/kelebek camlari ve arka bagaj cami yuvalari + takili B-Rep cam panelleri" }
                });
                TriggerLiveVisualRefresh(doc, livePauseMs);

                // =========================================================================
                // MODULE 5: Single Continuous Panoramic Glass Roof (Tek Parca Cam Tavan)
                //   - NO transverse roof crossbar ("tavan gergisi yok")
                //   - NO split twin sunroof ("cift sunroof yok, tek cam tavan var")
                //   - Recessed 14 mm thick B-Rep panoramic glass panel installed!
                // =========================================================================
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, rightPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;

                ISketch skSunroof = doc.SketchManager.ActiveSketch as ISketch;
                // Single continuous panoramic roof opening from Z = -1060 mm to Z = +180 mm (Length = 1240 mm, Width = 980 mm)
                double[][] singlePanoramicOpeningYZ = new double[][]
                {
                    new double[] { 0.0, 1340.0,   180.0, 35.0 },
                    new double[] { 0.0, 1540.0,   180.0,  0.0 },
                    new double[] { 0.0, 1540.0, -1060.0,  0.0 },
                    new double[] { 0.0, 1340.0, -1060.0, 35.0 }
                };
                drawClosedPolygonWorld(skSunroof, singlePanoramicOpeningYZ);

                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skSunroofFeat = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skSunroofFeat.Select2(false, 0);

                IFeature featSunroofCut = doc.FeatureManager.FeatureCut4(
                    true, false, false,
                    (int)swEndConditions_e.swEndCondMidPlane,
                    (int)swEndConditions_e.swEndCondMidPlane,
                    MmToMeters(980.0), MmToMeters(980.0),
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false, false,
                    false, true, false, false, false,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false, false);

                if (featSunroofCut == null)
                {
                    throw new InvalidOperationException("Modul 5A (Ateca_Single_Panoramic_Roof_Opening) olusturulamadi.");
                }
                try { featSunroofCut.Name = "Ateca_Single_Panoramic_Roof_Opening"; } catch { }

                // 5B. Install Single Continuous Panoramic Glass Roof Panel (14 mm thick seamless glass sheet, Width = 1010 mm)
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, rightPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;

                ISketch skPanoGlass = doc.SketchManager.ActiveSketch as ISketch;
                double[][] singlePanoGlassYZ = new double[][]
                {
                    new double[] { 0.0, 1466.0,   198.0, 6.0 },
                    new double[] { 0.0, 1474.0, -1078.0, 6.0 },
                    new double[] { 0.0, 1458.0, -1078.0, 6.0 },
                    new double[] { 0.0, 1450.0,   198.0, 6.0 }
                };
                drawClosedPolygonWorld(skPanoGlass, singlePanoGlassYZ);

                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skPanoGlassFeat = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skPanoGlassFeat.Select2(false, 0);

                IFeature featPanoGlass = doc.FeatureManager.FeatureExtrusion3(
                    true, false, false,
                    (int)swEndConditions_e.swEndCondMidPlane, 0,
                    MmToMeters(1010.0), 0.0, // |X| <= 505 mm (embeds 15 mm into roof side rails)
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false,
                    true, false, true,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false);

                if (featPanoGlass != null)
                {
                    try { featPanoGlass.Name = "Ateca_Single_Panoramic_Roof_Glass"; } catch { }
                    applyFeatureFaceMaterial(featPanoGlass, glassMaterial);
                }

                createdModules.Add(new Dictionary<string, object>
                {
                    { "module", 5 },
                    { "name", "Ateca_Single_Panoramic_Roof_Glass" },
                    { "type", featSunroofCut.GetTypeName2() },
                    { "status", "Basarili" },
                    { "description", "Tek parca panoramik cam tavan yuvasi (1240x980 mm, orta tavan gergisi kaldirildi) ve takili tek parca panoramik cam tavan paneli" }
                });
                TriggerLiveVisualRefresh(doc, livePauseMs);

                // =========================================================================
                // MODULE 6: Sculpted Cockpit Dashboard & Open HVAC / AC Air Vents
                //   - Smooth rounded dashboard contour
                //   - Sculpted driver instrument binnacle hood
                //   - 4 Open Dashboard AC Air Vents (Klima Hava Kanallari) + Defroster Vents
                // =========================================================================
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, rightPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;

                ISketch skDash = doc.SketchManager.ActiveSketch as ISketch;
                double[][] dashProfileYZ = new double[][]
                {
                    new double[] { 0.0, 440.0,  800.0, 35.0 },
                    new double[] { 0.0, 825.0, 1110.0, 45.0 },
                    new double[] { 0.0, 895.0,  860.0, 65.0 },
                    new double[] { 0.0, 825.0,  645.0, 45.0 },
                    new double[] { 0.0, 615.0,  645.0, 40.0 },
                    new double[] { 0.0, 440.0,  695.0, 35.0 }
                };
                drawClosedPolygonWorld(skDash, dashProfileYZ);

                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skDashFeat = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skDashFeat.Select2(false, 0);

                IFeature featDash = doc.FeatureManager.FeatureExtrusion3(
                    true, false, false,
                    (int)swEndConditions_e.swEndCondMidPlane, 0,
                    MmToMeters(1380.0), 0.0,
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false,
                    true, false, true,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false);

                if (featDash == null)
                {
                    throw new InvalidOperationException("Modul 6 (Ateca_Cockpit_Dashboard) olusturulamadi.");
                }
                try { featDash.Name = "Ateca_Cockpit_Dashboard"; } catch { }
                applyFeatureFaceMaterial(featDash, dashboardMaterial);

                // 6B. Sculpt Driver Instrument Binnacle Hood & Open 4 Front Dashboard HVAC / AC Air Vents (on Front Plane)
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, frontPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;

                ISketch skDashFront = doc.SketchManager.ActiveSketch as ISketch;
                // Upper dashboard contour relief (leaves raised curved LHD Driver Instrument Binnacle Hood at X in [-645, -235] mm)
                double[][] dashTopSculptXY = new double[][]
                {
                    new double[] { -680.0, 845.0, 0.0,  0.0 },
                    new double[] { -645.0, 845.0, 0.0, 40.0 },
                    new double[] { -595.0, 898.0, 0.0, 60.0 },
                    new double[] { -285.0, 898.0, 0.0, 60.0 },
                    new double[] { -235.0, 845.0, 0.0, 50.0 },
                    new double[] {  680.0, 845.0, 0.0,  0.0 },
                    new double[] {  680.0, 925.0, 0.0,  0.0 },
                    new double[] { -680.0, 925.0, 0.0,  0.0 }
                };
                drawClosedPolygonWorld(skDashFront, dashTopSculptXY);

                // 4 Dashboard HVAC / AC Air Vent Ducts (Left Driver, Center-Left, Center-Right, Right Passenger)
                // Each vent has upper and lower louver slots for realistic HVAC airflow distribution
                double[][] ventCentersX = new double[][]
                {
                    new double[] { -625.0, -505.0 }, // Driver Left Outer AC Vent (LHD)
                    new double[] { -225.0,  -80.0 }, // Center-Left AC Vent
                    new double[] {   80.0,  225.0 }, // Center-Right AC Vent
                    new double[] {  505.0,  625.0 }  // Passenger Right Outer AC Vent
                };
                foreach (double[] vx in ventCentersX)
                {
                    // Upper louver channel of AC vent
                    double[][] ventUpperSlot = new double[][]
                    {
                        new double[] { vx[0], 746.0, 0.0, 8.0 },
                        new double[] { vx[1], 746.0, 0.0, 8.0 },
                        new double[] { vx[1], 776.0, 0.0, 8.0 },
                        new double[] { vx[0], 776.0, 0.0, 8.0 }
                    };
                    drawClosedPolygonWorld(skDashFront, ventUpperSlot);

                    // Lower louver channel of AC vent
                    double[][] ventLowerSlot = new double[][]
                    {
                        new double[] { vx[0], 708.0, 0.0, 8.0 },
                        new double[] { vx[1], 708.0, 0.0, 8.0 },
                        new double[] { vx[1], 736.0, 0.0, 8.0 },
                        new double[] { vx[0], 736.0, 0.0, 8.0 }
                    };
                    drawClosedPolygonWorld(skDashFront, ventLowerSlot);
                }

                // LHD Driver Instrument Cluster Recessed Dial Hood Bezel (X in [-570, -310] mm, Y in [795, 868] mm)
                double[][] clusterBezelXY = new double[][]
                {
                    new double[] { -570.0, 795.0, 0.0, 18.0 },
                    new double[] { -310.0, 795.0, 0.0, 18.0 },
                    new double[] { -330.0, 868.0, 0.0, 28.0 },
                    new double[] { -550.0, 868.0, 0.0, 28.0 }
                };
                drawClosedPolygonWorld(skDashFront, clusterBezelXY);

                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skDashFrontFeat = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skDashFrontFeat.Select2(false, 0);

                // MidPlane depth = 1520 mm cuts Z in [-760, +760] mm (penetrates 115 mm deep into dashboard face at Z=645..760 mm!)
                IFeature featDashHvacCut = doc.FeatureManager.FeatureCut4(
                    true, false, false,
                    (int)swEndConditions_e.swEndCondMidPlane,
                    (int)swEndConditions_e.swEndCondMidPlane,
                    MmToMeters(1520.0), MmToMeters(1520.0),
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false, false,
                    false, true, false, false, false,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false, false);

                if (featDashHvacCut != null)
                {
                    try { featDashHvacCut.Name = "Ateca_Dashboard_HVAC_Air_Vents"; } catch { }
                    applyFeatureFaceMaterial(featDashHvacCut, hvacVentAccentMaterial);
                }

                createdModules.Add(new Dictionary<string, object>
                {
                    { "module", 6 },
                    { "name", featDash.Name },
                    { "type", featDash.GetTypeName2() },
                    { "status", "Basarili" },
                    { "description", "Yumusak hatli on gogus (Dashboard), kavisli gosterge siperligi ve 4 adet acik klima hava kanali (HVAC menfezleri)" }
                });
                TriggerLiveVisualRefresh(doc, livePauseMs);

                // =========================================================================
                // MODULE 7: 3D Round 3-Spoke Steering Wheel Assembly & Interior Rearview Mirror
                // =========================================================================
                // 7A. Smoothly Rounded Interior Rearview Mirror (Z = +175..+225 mm, Y = 1195..1410 mm)
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, rightPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;

                ISketch skMirror = doc.SketchManager.ActiveSketch as ISketch;
                double[][] mirrorStemYZ = new double[][]
                {
                    new double[] { 0.0, 1230.0, 185.0, 8.0 },
                    new double[] { 0.0, 1410.0, 185.0, 0.0 },
                    new double[] { 0.0, 1410.0, 225.0, 0.0 },
                    new double[] { 0.0, 1230.0, 225.0, 8.0 }
                };
                drawClosedPolygonWorld(skMirror, mirrorStemYZ);

                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skMirrorFeat = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skMirrorFeat.Select2(false, 0);

                IFeature featMirrorStem = doc.FeatureManager.FeatureExtrusion3(
                    true, false, false,
                    (int)swEndConditions_e.swEndCondMidPlane, 0,
                    MmToMeters(38.0), 0.0,
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false,
                    true, false, true,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false);
                if (featMirrorStem != null)
                {
                    try { featMirrorStem.Name = "Ateca_Rearview_Mirror_Stem"; } catch { }
                    applyFeatureFaceMaterial(featMirrorStem, dashboardMaterial);
                }

                doc.ClearSelection2(true);
                SelectReferencePlane(doc, rightPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;

                ISketch skMirrorBody = doc.SketchManager.ActiveSketch as ISketch;
                double[][] mirrorBodyYZ = new double[][]
                {
                    new double[] { 0.0, 1195.0, 175.0, 14.0 },
                    new double[] { 0.0, 1280.0, 175.0, 14.0 },
                    new double[] { 0.0, 1280.0, 210.0, 14.0 },
                    new double[] { 0.0, 1195.0, 210.0, 14.0 }
                };
                drawClosedPolygonWorld(skMirrorBody, mirrorBodyYZ);

                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skMirrorBodyFeat = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skMirrorBodyFeat.Select2(false, 0);

                IFeature featMirrorBody = doc.FeatureManager.FeatureExtrusion3(
                    true, false, false,
                    (int)swEndConditions_e.swEndCondMidPlane, 0,
                    MmToMeters(306.0), 0.0,
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false,
                    true, false, true,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false);

                if (featMirrorBody != null)
                {
                    try { featMirrorBody.Name = "Ateca_Interior_Rearview_Mirror"; } catch { }
                    applyFeatureFaceMaterial(featMirrorBody, dashboardMaterial);
                }

                // 7B. True 3D Circular 3-Spoke Steering Wheel & Column (Centered at Driver Xc = +440 mm, Yc = 775 mm)
                // Stage 1: Extrude Steering Column Shaft (Y in [753, 804] mm, Z in [495, 670] mm) and trim to Driver X in [402, 478] mm on Front Plane
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, rightPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;

                ISketch skColShaft = doc.SketchManager.ActiveSketch as ISketch;
                double[][] colShaftYZ = new double[][]
                {
                    new double[] { 0.0, 777.0, 670.0,  3.0 }, // Anchored inside solid dashboard bar (Y in [777, 794] mm, above AC vents)
                    new double[] { 0.0, 794.0, 670.0,  3.0 },
                    new double[] { 0.0, 804.0, 643.0,  6.0 }, // Column top just in front of dashboard face (Z=645)
                    new double[] { 0.0, 804.0, 495.0,  6.0 }, // Column top inside steering wheel central hub
                    new double[] { 0.0, 753.0, 495.0,  6.0 }, // Column bottom inside steering wheel central hub
                    new double[] { 0.0, 753.0, 643.0,  6.0 }  // Column bottom just in front of dashboard face (Z=645)
                };
                drawClosedPolygonWorld(skColShaft, colShaftYZ);

                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skColShaftFeat = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skColShaftFeat.Select2(false, 0);

                IFeature featColShaft = doc.FeatureManager.FeatureExtrusion3(
                    true, false, false,
                    (int)swEndConditions_e.swEndCondMidPlane, 0,
                    MmToMeters(956.0), 0.0, // |X| <= 478 mm
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false,
                    true, false, true,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false);

                if (featColShaft != null)
                {
                    try { featColShaft.Name = "Ateca_Steering_Column_Shaft"; } catch { }
                    applyFeatureFaceMaterial(featColShaft, dashboardMaterial);

                    // Trim Column Shaft on Front Plane for X in [-402, +490] mm (leaves pure LHD driver shaft at X in [-478, -402] mm without touching floor pan!)
                    doc.ClearSelection2(true);
                    SelectReferencePlane(doc, frontPlane);
                    doc.SketchManager.InsertSketch(true);
                    doc.SketchManager.AddToDB = true;
                    ISketch skColFrontTrim = doc.SketchManager.ActiveSketch as ISketch;
                    double[][] colFrontTrimXY = new double[][]
                    {
                        new double[] { -402.0, 748.0, 0.0, 0.0 },
                        new double[] {  490.0, 748.0, 0.0, 0.0 },
                        new double[] {  490.0, 809.0, 0.0, 0.0 },
                        new double[] { -402.0, 809.0, 0.0, 0.0 }
                    };
                    drawClosedPolygonWorld(skColFrontTrim, colFrontTrimXY);
                    doc.SketchManager.AddToDB = false;
                    doc.SketchManager.InsertSketch(true);
                    IFeature skColFrontTrimFeat = FindLastSketchFeature(doc, null);
                    doc.ClearSelection2(true);
                    skColFrontTrimFeat.Select2(false, 0);
                    IFeature featColFrontCut = doc.FeatureManager.FeatureCut4(
                        true, false, false,
                        (int)swEndConditions_e.swEndCondMidPlane,
                        (int)swEndConditions_e.swEndCondMidPlane,
                        MmToMeters(1288.0), MmToMeters(1288.0), // Z in [-644, +644] mm (stops right in front of Z=645 dashboard!)
                        false, false, false, false, 0.0, 0.0,
                        false, false, false, false, false,
                        false, true, false, false, false,
                        (int)swStartConditions_e.swStartSketchPlane, 0.0, false, false);
                    if (featColFrontCut != null)
                    {
                        try { featColFrontCut.Name = "Ateca_Steering_Column_Shaft_Trim"; } catch { }
                        applyFeatureFaceMaterial(featColFrontCut, dashboardMaterial);
                    }
                }

                // Stage 2: Extrude Tilted Steering Wheel Rim & Hub (Y in [600, 950] mm, Z in [442, 555] mm) and cut Circular Rim + 3 Open Spoke Windows
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, rightPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;

                ISketch skSteer = doc.SketchManager.ActiveSketch as ISketch;
                double[][] steerYZ = new double[][]
                {
                    new double[] { 0.0, 940.0, 555.0, 16.0 }, // Steering wheel upper rim front
                    new double[] { 0.0, 950.0, 512.0, 16.0 }, // Steering wheel upper rim back
                    new double[] { 0.0, 610.0, 442.0, 16.0 }, // Steering wheel lower rim back
                    new double[] { 0.0, 600.0, 485.0, 16.0 }  // Steering wheel lower rim front
                };
                drawClosedPolygonWorld(skSteer, steerYZ);

                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skSteerFeat = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skSteerFeat.Select2(false, 0);

                IFeature featSteer = doc.FeatureManager.FeatureExtrusion3(
                    true, false, false,
                    (int)swEndConditions_e.swEndCondMidPlane, 0,
                    MmToMeters(1240.0), 0.0, // |X| <= 620 mm
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false,
                    true, false, true,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false);

                if (featSteer != null)
                {
                    try { featSteer.Name = "Ateca_Steering_Column_And_Wheel"; } catch { }
                    applyFeatureFaceMaterial(featSteer, dashboardMaterial);

                    // Step 7B-1: Trim outside the circular LHD steering wheel perimeter (Diameter = 350 mm, R = 175 mm at Xc=-440, Yc=775)
                    doc.ClearSelection2(true);
                    SelectReferencePlane(doc, frontPlane);
                    doc.SketchManager.InsertSketch(true);
                    doc.SketchManager.AddToDB = true;
                    ISketch skSteerCircleTrim = doc.SketchManager.ActiveSketch as ISketch;
                    double[][] steerOuterBoxXY = new double[][]
                    {
                        new double[] { -640.0, 580.0, 0.0, 0.0 },
                        new double[] {  640.0, 580.0, 0.0, 0.0 },
                        new double[] {  640.0, 965.0, 0.0, 0.0 },
                        new double[] { -640.0, 965.0, 0.0, 0.0 }
                    };
                    drawClosedPolygonWorld(skSteerCircleTrim, steerOuterBoxXY);

                    double[] swCenter = mapWorldPt(skSteerCircleTrim, -440.0, 775.0, 0.0);
                    double[] swEdge = mapWorldPt(skSteerCircleTrim, -440.0 + 175.0, 775.0, 0.0);
                    double swRadM = Math.Sqrt((swEdge[0] - swCenter[0]) * (swEdge[0] - swCenter[0]) + (swEdge[1] - swCenter[1]) * (swEdge[1] - swCenter[1]));
                    doc.SketchManager.CreateCircleByRadius(swCenter[0], swCenter[1], 0.0, swRadM);

                    doc.SketchManager.AddToDB = false;
                    doc.SketchManager.InsertSketch(true);
                    IFeature skSteerCircleFeat = FindLastSketchFeature(doc, null);
                    doc.ClearSelection2(true);
                    skSteerCircleFeat.Select2(false, 0);
                    IFeature featSteerCircleCut = doc.FeatureManager.FeatureCut4(
                        true, false, false,
                        (int)swEndConditions_e.swEndCondMidPlane,
                        (int)swEndConditions_e.swEndCondMidPlane,
                        MmToMeters(1140.0), MmToMeters(1140.0), // Z in [-570, +570] mm
                        false, false, false, false, 0.0, 0.0,
                        false, false, false, false, false,
                        false, true, false, false, false,
                        (int)swStartConditions_e.swStartSketchPlane, 0.0, false, false);
                    if (featSteerCircleCut != null)
                    {
                        try { featSteerCircleCut.Name = "Ateca_Steering_Circular_Rim_Profile"; } catch { }
                        applyFeatureFaceMaterial(featSteerCircleCut, dashboardMaterial);
                    }

                    // Step 7B-2: Cut the 3-Spoke Open Windows inside the LHD Steering Wheel Rim (Upper D-window + Lower-Left & Lower-Right windows at Xc=-440 mm)
                    doc.ClearSelection2(true);
                    SelectReferencePlane(doc, frontPlane);
                    doc.SketchManager.InsertSketch(true);
                    doc.SketchManager.AddToDB = true;
                    ISketch skSteerSpokes = doc.SketchManager.ActiveSketch as ISketch;

                    // Upper semi-circular window inside steering wheel rim (between hub Y=805 and inner rim R=138 mm)
                    double[][] upperWheelWindowXY = new double[][]
                    {
                        new double[] { -565.0, 805.0, 0.0, 18.0 },
                        new double[] { -315.0, 805.0, 0.0, 18.0 },
                        new double[] { -335.0, 880.0, 0.0, 55.0 },
                        new double[] { -440.0, 912.0, 0.0, 65.0 },
                        new double[] { -545.0, 880.0, 0.0, 55.0 }
                    };
                    drawClosedPolygonWorld(skSteerSpokes, upperWheelWindowXY);

                    // Lower-Right window (between right spoke, bottom spoke, central hub, and inner rim)
                    double[][] lowerRightWheelWindowXY = new double[][]
                    {
                        new double[] { -418.0, 645.0, 0.0, 15.0 },
                        new double[] { -340.0, 685.0, 0.0, 35.0 },
                        new double[] { -318.0, 752.0, 0.0, 15.0 },
                        new double[] { -385.0, 752.0, 0.0, 15.0 },
                        new double[] { -418.0, 715.0, 0.0, 15.0 }
                    };
                    drawClosedPolygonWorld(skSteerSpokes, lowerRightWheelWindowXY);

                    // Lower-Left window (between left spoke, bottom spoke, central hub, and inner rim)
                    double[][] lowerLeftWheelWindowXY = new double[][]
                    {
                        new double[] { -540.0, 685.0, 0.0, 35.0 },
                        new double[] { -462.0, 645.0, 0.0, 15.0 },
                        new double[] { -462.0, 715.0, 0.0, 15.0 },
                        new double[] { -495.0, 752.0, 0.0, 15.0 },
                        new double[] { -562.0, 752.0, 0.0, 15.0 }
                    };
                    drawClosedPolygonWorld(skSteerSpokes, lowerLeftWheelWindowXY);

                    doc.SketchManager.AddToDB = false;
                    doc.SketchManager.InsertSketch(true);
                    IFeature skSteerSpokesFeat = FindLastSketchFeature(doc, null);
                    doc.ClearSelection2(true);
                    skSteerSpokesFeat.Select2(false, 0);
                    IFeature featSteerSpokesCut = doc.FeatureManager.FeatureCut4(
                        true, false, false,
                        (int)swEndConditions_e.swEndCondMidPlane,
                        (int)swEndConditions_e.swEndCondMidPlane,
                        MmToMeters(1140.0), MmToMeters(1140.0), // Z in [-570, +570] mm (cuts right through wheel rim!)
                        false, false, false, false, 0.0, 0.0,
                        false, false, false, false, false,
                        false, true, false, false, false,
                        (int)swStartConditions_e.swStartSketchPlane, 0.0, false, false);
                    if (featSteerSpokesCut != null)
                    {
                        try { featSteerSpokesCut.Name = "Ateca_Steering_3Spoke_Cutouts"; } catch { }
                        applyFeatureFaceMaterial(featSteerSpokesCut, dashboardMaterial);
                    }
                }

                createdModules.Add(new Dictionary<string, object>
                {
                    { "module", 7 },
                    { "name", "Ateca_Steering_Column_And_Wheel" },
                    { "type", "Extrusion" },
                    { "status", "Basarili" },
                    { "description", "3B Yuvarlak 3 kollu direksiyon simidi (Cap=350 mm, Gobek=124 mm), direksiyon kolonu ve ic dikiz aynasi" }
                });
                TriggerLiveVisualRefresh(doc, livePauseMs);

                // =========================================================================
                // MODULE 8: Smooth Ergonomic Front Bucket Seats (Left & Right) + Rounded Headrests
                //   - All sharp seat corners replaced with tangent circular arcs (R = 35..75 mm)
                //   - Sculpted upper shoulder bolsters & pillow-shaped narrower headrests (Width = 240 mm)
                // =========================================================================
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, rightPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;

                ISketch skFrontSeats = doc.SketchManager.ActiveSketch as ISketch;
                double[][] frontSeatYZ = new double[][]
                {
                    new double[] { 0.0,  110.0,  260.0,  0.0 }, // Seat floor riser front (inside 140 mm floor pan)
                    new double[] { 0.0,  220.0,  315.0, 45.0 }, // Cushion lower front curve
                    new double[] { 0.0,  385.0,  378.0, 50.0 }, // Smooth rounded front thigh bolster
                    new double[] { 0.0,  420.0,  325.0, 55.0 }, // Cushion top front curve
                    new double[] { 0.0,  360.0,  -60.0, 65.0 }, // Smooth cushion-to-backrest bight
                    new double[] { 0.0,  970.0, -240.0, 50.0 }, // Smooth upper backrest shoulder front
                    new double[] { 0.0,  995.0, -280.0, 22.0 }, // Headrest neck post front
                    new double[] { 0.0, 1218.0, -250.0, 42.0 }, // Smooth pillow headrest top front
                    new double[] { 0.0, 1226.0, -355.0, 42.0 }, // Smooth pillow headrest top rear
                    new double[] { 0.0, 1005.0, -382.0, 32.0 }, // Smooth pillow headrest bottom rear
                    new double[] { 0.0,  970.0, -352.0, 50.0 }, // Smooth backrest upper rear
                    new double[] { 0.0,  330.0, -235.0, 65.0 }, // Smooth backrest lower rear curve
                    new double[] { 0.0,  110.0, -180.0,  0.0 }  // Seat floor riser rear
                };
                drawClosedPolygonWorld(skFrontSeats, frontSeatYZ);

                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skFrontSeatsFeat = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skFrontSeatsFeat.Select2(false, 0);

                IFeature featFrontSeats = doc.FeatureManager.FeatureExtrusion3(
                    true, false, false,
                    (int)swEndConditions_e.swEndCondMidPlane, 0,
                    MmToMeters(1270.0), 0.0, // |X| <= 635 mm
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false,
                    true, false, true,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false);

                if (featFrontSeats == null)
                {
                    throw new InvalidOperationException("Modul 8 (Ateca_Front_Bucket_Seats) olusturulamadi.");
                }
                try { featFrontSeats.Name = "Ateca_Front_Bucket_Seats"; } catch { }
                applyFeatureFaceMaterial(featFrontSeats, seatUpholsteryMaterial);

                // 8B. Separate Left & Right Front Seats (350 mm Center Aisle on Right Plane, keeping below rearview mirror!)
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, rightPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;

                ISketch skSeatAisle = doc.SketchManager.ActiveSketch as ISketch;
                double[][] seatAisleYZ = new double[][]
                {
                    new double[] { 0.0,  140.0,  410.0, 0.0 },
                    new double[] { 0.0, 1050.0,  410.0, 0.0 },
                    new double[] { 0.0, 1050.0, -150.0, 0.0 },
                    new double[] { 0.0, 1260.0, -150.0, 0.0 },
                    new double[] { 0.0, 1260.0, -420.0, 0.0 },
                    new double[] { 0.0,  140.0, -420.0, 0.0 }
                };
                drawClosedPolygonWorld(skSeatAisle, seatAisleYZ);

                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skSeatAisleFeat = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skSeatAisleFeat.Select2(false, 0);

                IFeature featSeatAisleCut = doc.FeatureManager.FeatureCut4(
                    true, false, false,
                    (int)swEndConditions_e.swEndCondMidPlane,
                    (int)swEndConditions_e.swEndCondMidPlane,
                    MmToMeters(350.0), MmToMeters(350.0),
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false, false,
                    false, true, false, false, false,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false, false);

                if (featSeatAisleCut != null)
                {
                    try { featSeatAisleCut.Name = "Ateca_Front_Seats_Center_Aisle"; } catch { }
                    applyFeatureFaceMaterial(featSeatAisleCut, seatUpholsteryMaterial);
                }

                // 8C. Sculpt Rounded Seat Shoulders, Cushion Bolsters & Narrower Pillow Headrests (on Front Plane, MidPlane = 820 mm)
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, frontPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;

                ISketch skSeatSculpt = doc.SketchManager.ActiveSketch as ISketch;
                foreach (double signX in new double[] { -1.0, 1.0 })
                {
                    // Sculpt outer & inner upper shoulder bolsters + round the 240 mm wide pillow headrest (Xc = signX * 405 mm)
                    double[][] seatUpperSculptXY = new double[][]
                    {
                        new double[] { signX * 650.0,  760.0, 0.0,  0.0 },
                        new double[] { signX * 635.0,  760.0, 0.0, 65.0 },
                        new double[] { signX * 595.0,  965.0, 0.0, 55.0 },
                        new double[] { signX * 525.0,  985.0, 0.0, 20.0 },
                        new double[] { signX * 525.0, 1225.0, 0.0, 55.0 },
                        new double[] { signX * 285.0, 1225.0, 0.0, 55.0 },
                        new double[] { signX * 285.0,  985.0, 0.0, 20.0 },
                        new double[] { signX * 215.0,  965.0, 0.0, 55.0 },
                        new double[] { signX * 175.0,  760.0, 0.0, 65.0 },
                        new double[] { signX * 165.0,  760.0, 0.0,  0.0 },
                        new double[] { signX * 165.0, 1260.0, 0.0,  0.0 },
                        new double[] { signX * 650.0, 1260.0, 0.0,  0.0 }
                    };
                    drawClosedPolygonWorld(skSeatSculpt, seatUpperSculptXY);
                }

                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skSeatSculptFeat = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skSeatSculptFeat.Select2(false, 0);

                IFeature featSeatSculptCut = doc.FeatureManager.FeatureCut4(
                    true, false, false,
                    (int)swEndConditions_e.swEndCondMidPlane,
                    (int)swEndConditions_e.swEndCondMidPlane,
                    MmToMeters(820.0), MmToMeters(820.0), // Z in [-410, +410] mm
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false, false,
                    false, true, false, false, false,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false, false);

                if (featSeatSculptCut != null)
                {
                    try { featSeatSculptCut.Name = "Ateca_Front_Seats_Rounded_Bolsters_And_Headrests"; } catch { }
                    applyFeatureFaceMaterial(featSeatSculptCut, seatUpholsteryMaterial);
                }

                createdModules.Add(new Dictionary<string, object>
                {
                    { "module", 8 },
                    { "name", featFrontSeats.Name },
                    { "type", featFrontSeats.GetTypeName2() },
                    { "status", "Basarili" },
                    { "description", "Yumusak kavisli ergonomik on koltuklar, yuvarlatilmis yan destekler ve yastik formlu on koltuk basliklari" }
                });
                TriggerLiveVisualRefresh(doc, livePauseMs);

                // =========================================================================
                // MODULE 9: Smooth Center Console/Armrest (with Rear AC Vents) & Smooth 60/40 Rear Bench Seat
                // =========================================================================
                // 9A. Smoothly Rounded Center Tunnel Console & Raised Padded Armrest (Width = 204 mm)
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, rightPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;

                ISketch skConsole = doc.SketchManager.ActiveSketch as ISketch;
                double[][] consoleYZ = new double[][]
                {
                    new double[] { 0.0, 110.0,  720.0,  0.0 },
                    new double[] { 0.0, 560.0,  720.0, 35.0 },
                    new double[] { 0.0, 540.0,  220.0, 28.0 },
                    new double[] { 0.0, 668.0,  195.0, 42.0 },
                    new double[] { 0.0, 678.0, -165.0, 42.0 },
                    new double[] { 0.0, 110.0, -200.0,  0.0 }
                };
                drawClosedPolygonWorld(skConsole, consoleYZ);

                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skConsoleFeat = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skConsoleFeat.Select2(false, 0);

                IFeature featConsole = doc.FeatureManager.FeatureExtrusion3(
                    true, false, false,
                    (int)swEndConditions_e.swEndCondMidPlane, 0,
                    MmToMeters(204.0), 0.0, // X in [-102, +102] mm
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false,
                    true, false, true,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false);

                if (featConsole != null)
                {
                    try { featConsole.Name = "Ateca_Center_Console_And_Armrest"; } catch { }
                    applyFeatureFaceMaterial(featConsole, dashboardMaterial);

                    // Open Rear Passenger HVAC / AC Air Vents on the back of the Center Console (X in [-72,-14] & [+14,+72] mm, Y in [405, 510] mm)
                    doc.ClearSelection2(true);
                    SelectReferencePlane(doc, frontPlane);
                    doc.SketchManager.InsertSketch(true);
                    doc.SketchManager.AddToDB = true;
                    ISketch skRearVents = doc.SketchManager.ActiveSketch as ISketch;
                    foreach (double signX in new double[] { -1.0, 1.0 })
                    {
                        double[][] rearVentXY = new double[][]
                        {
                            new double[] { signX * 14.0, 405.0, 0.0, 8.0 },
                            new double[] { signX * 72.0, 405.0, 0.0, 8.0 },
                            new double[] { signX * 72.0, 510.0, 0.0, 8.0 },
                            new double[] { signX * 14.0, 510.0, 0.0, 8.0 }
                        };
                        drawClosedPolygonWorld(skRearVents, rearVentXY);
                    }
                    doc.SketchManager.AddToDB = false;
                    doc.SketchManager.InsertSketch(true);
                    IFeature skRearVentsFeat = FindLastSketchFeature(doc, null);
                    doc.ClearSelection2(true);
                    skRearVentsFeat.Select2(false, 0);
                    IFeature featRearVentsCut = doc.FeatureManager.FeatureCut4(
                        true, false, false,
                        (int)swEndConditions_e.swEndCondMidPlane,
                        (int)swEndConditions_e.swEndCondMidPlane,
                        MmToMeters(440.0), MmToMeters(440.0), // Z in [-220, +220] mm (cuts rear face of console at Z=-185 mm!)
                        false, false, false, false, 0.0, 0.0,
                        false, false, false, false, false,
                        false, true, false, false, false,
                        (int)swStartConditions_e.swStartSketchPlane, 0.0, false, false);
                    if (featRearVentsCut != null)
                    {
                        try { featRearVentsCut.Name = "Ateca_Rear_Console_HVAC_Air_Vents"; } catch { }
                        applyFeatureFaceMaterial(featRearVentsCut, hvacVentAccentMaterial);
                    }
                }

                // 9B. Smooth Ergonomic Rear 3-Passenger 60/40 Bench Seat + 3 Rounded Pillow Headrests
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, rightPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;

                ISketch skRearBench = doc.SketchManager.ActiveSketch as ISketch;
                double[][] rearBenchYZ = new double[][]
                {
                    new double[] { 0.0,  110.0,  -620.0,  0.0 },
                    new double[] { 0.0,  380.0,  -582.0, 50.0 },
                    new double[] { 0.0,  412.0,  -635.0, 55.0 },
                    new double[] { 0.0,  362.0,  -968.0, 65.0 },
                    new double[] { 0.0, 1020.0, -1178.0, 45.0 },
                    new double[] { 0.0, 1188.0, -1188.0, 42.0 },
                    new double[] { 0.0, 1194.0, -1308.0, 42.0 },
                    new double[] { 0.0, 1020.0, -1336.0, 50.0 },
                    new double[] { 0.0,  475.0, -1210.0, 55.0 },
                    new double[] { 0.0,  475.0, -1040.0, 40.0 },
                    new double[] { 0.0,  110.0,  -960.0,  0.0 }
                };
                drawClosedPolygonWorld(skRearBench, rearBenchYZ);

                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skRearBenchFeat = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skRearBenchFeat.Select2(false, 0);

                IFeature featRearBench = doc.FeatureManager.FeatureExtrusion3(
                    true, false, false,
                    (int)swEndConditions_e.swEndCondMidPlane, 0,
                    MmToMeters(1310.0), 0.0, // X in [-655, +655] mm
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false,
                    true, false, true,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false);

                if (featRearBench == null)
                {
                    throw new InvalidOperationException("Modul 9B (Ateca_Rear_Bench_Seats) olusturulamadi.");
                }
                try { featRearBench.Name = "Ateca_Rear_Bench_Seats_60_40"; } catch { }
                applyFeatureFaceMaterial(featRearBench, seatUpholsteryMaterial);

                // Sculpt the 3 separate Rear Headrests (Left [-610, -355], Center [-130, +130], Right [+355, +610])
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, rightPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;

                ISketch skRearHrCut = doc.SketchManager.ActiveSketch as ISketch;
                double[][] rearHrCutYZ = new double[][]
                {
                    new double[] { 0.0, 1022.0, -1155.0, 15.0 },
                    new double[] { 0.0, 1225.0, -1155.0,  0.0 },
                    new double[] { 0.0, 1225.0, -1355.0,  0.0 },
                    new double[] { 0.0, 1022.0, -1355.0, 15.0 }
                };
                drawClosedPolygonWorld(skRearHrCut, rearHrCutYZ);

                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skRearHrCutFeat = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skRearHrCutFeat.Select2(false, 0);

                IFeature featRearHrCut = doc.FeatureManager.FeatureCut4(
                    true, false, false,
                    (int)swEndConditions_e.swEndCondMidPlane,
                    (int)swEndConditions_e.swEndCondMidPlane,
                    MmToMeters(710.0), MmToMeters(710.0), // Cuts X in [-355, +355] mm
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false, false,
                    false, true, false, false, false,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false, false);

                if (featRearHrCut != null)
                {
                    try { featRearHrCut.Name = "Ateca_Rear_Headrest_Spacing_Cut"; } catch { }
                    applyFeatureFaceMaterial(featRearHrCut, seatUpholsteryMaterial);
                }

                // Re-extrude the Smooth Rounded Center Rear Headrest (Width = 260 mm, X in [-130, +130] mm)
                doc.ClearSelection2(true);
                SelectReferencePlane(doc, rightPlane);
                doc.SketchManager.InsertSketch(true);
                doc.SketchManager.AddToDB = true;

                ISketch skCenterHr = doc.SketchManager.ActiveSketch as ISketch;
                double[][] centerHrYZ = new double[][]
                {
                    new double[] { 0.0, 1005.0, -1178.0, 15.0 },
                    new double[] { 0.0, 1188.0, -1188.0, 42.0 },
                    new double[] { 0.0, 1194.0, -1308.0, 42.0 },
                    new double[] { 0.0, 1005.0, -1328.0, 15.0 }
                };
                drawClosedPolygonWorld(skCenterHr, centerHrYZ);

                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);

                IFeature skCenterHrFeat = FindLastSketchFeature(doc, null);
                doc.ClearSelection2(true);
                skCenterHrFeat.Select2(false, 0);

                IFeature featCenterHr = doc.FeatureManager.FeatureExtrusion3(
                    true, false, false,
                    (int)swEndConditions_e.swEndCondMidPlane, 0,
                    MmToMeters(260.0), 0.0, // X in [-130, +130] mm
                    false, false, false, false, 0.0, 0.0,
                    false, false, false, false,
                    true, false, true,
                    (int)swStartConditions_e.swStartSketchPlane, 0.0, false);

                if (featCenterHr != null)
                {
                    try { featCenterHr.Name = "Ateca_Rear_Center_Headrest"; } catch { }
                    applyFeatureFaceMaterial(featCenterHr, seatUpholsteryMaterial);
                }

                createdModules.Add(new Dictionary<string, object>
                {
                    { "module", 9 },
                    { "name", featRearBench.Name },
                    { "type", featRearBench.GetTypeName2() },
                    { "status", "Basarili" },
                    { "description", "Yumusak hatli orta konsol/kolcak (2x arka klima hava kanalli) ve 3 kisilik kavisli 60/40 arka koltuk + 3 yastik baslik" }
                });
                TriggerLiveVisualRefresh(doc, livePauseMs);

                // =========================================================================
                // Final Rebuild, Material Pass & Viewport Orientation
                // =========================================================================
                doc.EditRebuild3();
                try
                {
                    IFeature fIter = doc.FirstFeature() as IFeature;
                    while (fIter != null)
                    {
                        string fName = fIter.Name ?? string.Empty;
                        if (fName == "Ateca_Side_Windows_Glass_Panels" ||
                            fName == "Ateca_Side_Windows_Inner_Recess" ||
                            fName == "Ateca_Windshield_And_Rear_Glass_Panels" ||
                            fName == "Ateca_Single_Panoramic_Roof_Glass")
                        {
                            applyFeatureFaceMaterial(fIter, glassMaterial);
                        }
                        fIter = fIter.GetNextFeature() as IFeature;
                    }
                    doc.GraphicsRedraw2();
                }
                catch { }
                doc.ClearSelection2(true);
                try
                {
                    doc.ShowNamedView2("*Isometric", (int)swStandardViews_e.swIsometricView);
                    doc.ViewZoomtofit2();
                    string bmpIso = Path.Combine(_workspaceRoot, "logs", "ateca_cad_iso.bmp");
                    doc.SaveBMP(bmpIso, 1280, 900);

                    doc.ShowNamedView2("*Top", (int)swStandardViews_e.swTopView);
                    doc.ViewZoomtofit2();
                    string bmpTop = Path.Combine(_workspaceRoot, "logs", "ateca_cad_top.bmp");
                    doc.SaveBMP(bmpTop, 1280, 900);

                    doc.ShowNamedView2("*Right", (int)swStandardViews_e.swRightView);
                    doc.ViewZoomtofit2();
                    string bmpRight = Path.Combine(_workspaceRoot, "logs", "ateca_cad_right.bmp");
                    doc.SaveBMP(bmpRight, 1280, 900);

                    doc.ShowNamedView2("*Isometric", (int)swStandardViews_e.swIsometricView);
                    doc.ViewZoomtofit2();
                }
                catch { }

                var geometry = GetSolidGeometrySummary(doc);
                var response = new Dictionary<string, object>();
                response["success"] = true;
                response["status"] = "Basarili";
                response["document_title"] = doc.GetTitle();
                response["scale_factor"] = 3.020677;
                response["overall_width_mm"] = 1841.0;
                response["overall_height_mm"] = 1502.0;
                response["overall_length_mm"] = 3605.7;
                response["module_count"] = createdModules.Count;
                response["modules"] = createdModules;
                response["geometry_summary"] = geometry;
                return response;
            }
            finally
            {
                try
                {
                    app.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, prevInputDimVal);
                }
                catch { }
            }
        }

        public Dictionary<string, object> OpenAndInspectDocument(string filePath)
        {
            ISldWorks app = GetConnectedApp(true, true);
            string resolvedPath = filePath.Trim();
            if (!Path.IsPathRooted(resolvedPath))
            {
                resolvedPath = Path.Combine(_workspaceRoot, resolvedPath);
            }
            resolvedPath = Path.GetFullPath(resolvedPath);

            int errors = 0, warnings = 0;
            IModelDoc2 doc = app.OpenDoc6(
                resolvedPath,
                (int)swDocumentTypes_e.swDocPART,
                (int)swOpenDocOptions_e.swOpenDocOptions_Silent,
                "",
                ref errors,
                ref warnings);
            if (doc == null)
            {
                doc = app.ActiveDoc as IModelDoc2;
            }
            if (doc == null)
            {
                throw new InvalidOperationException("Belge acilamadi: " + resolvedPath);
            }

            try
            {
                int actErr = 0;
                app.ActivateDoc3(doc.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref actErr);
                doc.ClearSelection2(true);

                // X-Axis View (+X / Right Side View - YZ Plane)
                doc.ShowNamedView2("*Right", (int)swStandardViews_e.swRightView);
                doc.ViewZoomtofit2();
                doc.GraphicsRedraw2();
                doc.SaveBMP(Path.Combine(_workspaceRoot, "logs", "ateca_view_x_right.bmp"), 1600, 1100);

                // X-Axis View (-X / Left Driver Side View - YZ Plane)
                doc.ShowNamedView2("*Left", (int)swStandardViews_e.swLeftView);
                doc.ViewZoomtofit2();
                doc.GraphicsRedraw2();
                doc.SaveBMP(Path.Combine(_workspaceRoot, "logs", "ateca_view_x_left.bmp"), 1600, 1100);

                // Y-Axis View (+Y / Top Plan View - XZ Plane)
                doc.ShowNamedView2("*Top", (int)swStandardViews_e.swTopView);
                doc.ViewZoomtofit2();
                doc.GraphicsRedraw2();
                doc.SaveBMP(Path.Combine(_workspaceRoot, "logs", "ateca_view_y_top.bmp"), 1600, 1100);

                // Z-Axis View (+Z / Front View - XY Plane)
                doc.ShowNamedView2("*Front", (int)swStandardViews_e.swFrontView);
                doc.ViewZoomtofit2();
                doc.GraphicsRedraw2();
                doc.SaveBMP(Path.Combine(_workspaceRoot, "logs", "ateca_view_z_front.bmp"), 1600, 1100);

                // Z-Axis View (-Z / Back Rear View - XY Plane)
                doc.ShowNamedView2("*Back", (int)swStandardViews_e.swBackView);
                doc.ViewZoomtofit2();
                doc.GraphicsRedraw2();
                doc.SaveBMP(Path.Combine(_workspaceRoot, "logs", "ateca_view_z_back.bmp"), 1600, 1100);

                // Isometric 3D View
                doc.ShowNamedView2("*Isometric", (int)swStandardViews_e.swIsometricView);
                doc.ViewZoomtofit2();
                doc.GraphicsRedraw2();
                doc.SaveBMP(Path.Combine(_workspaceRoot, "logs", "ateca_view_isometric.bmp"), 1600, 1100);
            }
            catch { }

            var res = new Dictionary<string, object>();
            res["success"] = true;
            res["status"] = "Basarili";
            res["title"] = doc.GetTitle();
            res["path"] = doc.GetPathName();
            res["open_errors"] = errors;
            res["open_warnings"] = warnings;

            IPartDoc part = doc as IPartDoc;
            if (part != null)
            {
                try
                {
                    double[] box = part.GetPartBox(true) as double[];
                    if (box != null && box.Length >= 6)
                    {
                        res["part_size_mm"] = new double[] {
                            MetersToMm(box[3] - box[0]),
                            MetersToMm(box[4] - box[1]),
                            MetersToMm(box[5] - box[2])
                        };
                        res["part_min_mm"] = new double[] { MetersToMm(box[0]), MetersToMm(box[1]), MetersToMm(box[2]) };
                        res["part_max_mm"] = new double[] { MetersToMm(box[3]), MetersToMm(box[4]), MetersToMm(box[5]) };
                    }
                }
                catch { }

                var bodyGroups = new Dictionary<string, object>();
                int[] bTypes = new int[] { 0, 1, 2, 3, 4, -1 };
                foreach (int bt in bTypes)
                {
                    try
                    {
                        object[] bodies = part.GetBodies2(bt, false) as object[];
                        if (bodies != null && bodies.Length > 0)
                        {
                            var bList = new List<Dictionary<string, object>>();
                            int limit = Math.Min(bodies.Length, 30);
                            for (int i = 0; i < limit; i++)
                            {
                                IBody2 b = bodies[i] as IBody2;
                                if (b == null) continue;
                                var bi = new Dictionary<string, object>();
                                bi["name"] = b.Name;
                                bi["body_type"] = b.GetType();
                                try { bi["face_count"] = b.GetFaceCount(); } catch { }
                                try { bi["edge_count"] = b.GetEdgeCount(); } catch { }
                                try { bi["vertex_count"] = b.GetVertexCount(); } catch { }
                                try
                                {
                                    double[] bb = b.GetBodyBox() as double[];
                                    if (bb != null && bb.Length >= 6)
                                    {
                                        bi["size_mm"] = new double[] {
                                            MetersToMm(bb[3] - bb[0]),
                                            MetersToMm(bb[4] - bb[1]),
                                            MetersToMm(bb[5] - bb[2])
                                        };
                                        bi["min_mm"] = new double[] { MetersToMm(bb[0]), MetersToMm(bb[1]), MetersToMm(bb[2]) };
                                        bi["max_mm"] = new double[] { MetersToMm(bb[3]), MetersToMm(bb[4]), MetersToMm(bb[5]) };
                                    }
                                }
                                catch { }
                                bList.Add(bi);
                            }
                            var groupInfo = new Dictionary<string, object>();
                            groupInfo["total_count"] = bodies.Length;
                            groupInfo["sample"] = bList;
                            bodyGroups["type_" + bt] = groupInfo;
                        }
                    }
                    catch { }
                }
                res["body_groups"] = bodyGroups;
            }

            var featList = new List<Dictionary<string, object>>();
            IFeature feat = doc.FirstFeature() as IFeature;
            while (feat != null)
            {
                var fi = new Dictionary<string, object>();
                fi["name"] = feat.Name;
                fi["type"] = feat.GetTypeName2();
                try { fi["suppressed"] = feat.IsSuppressed(); } catch { }
                var subs = new List<Dictionary<string, object>>();
                try
                {
                    IFeature sf = feat.GetFirstSubFeature() as IFeature;
                    while (sf != null)
                    {
                        var sfi = new Dictionary<string, object>();
                        sfi["name"] = sf.Name;
                        sfi["type"] = sf.GetTypeName2();
                        subs.Add(sfi);
                        sf = sf.GetNextSubFeature() as IFeature;
                    }
                }
                catch { }
                if (subs.Count > 0) fi["sub_features"] = subs;
                featList.Add(fi);
                feat = feat.GetNextFeature() as IFeature;
            }
            res["feature_count"] = featList.Count;
            res["features"] = featList;
            return res;
        }

        private int SelectSuvCircularEdgesByRadius(IModelDoc2 doc, double targetRadiusM, double tolM, double[] eLat = null, double minAbsLatM = 0.0)
        {
            doc.ClearSelection2(true);
            IPartDoc part = doc as IPartDoc;
            if (part == null) return 0;
            object[] bodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            if (bodies == null) return 0;

            ISelectionMgr selMgr = (ISelectionMgr)doc.SelectionManager;
            SelectData selData = (SelectData)selMgr.CreateSelectData();
            selData.Mark = 1;

            int count = 0;
            foreach (object bObj in bodies)
            {
                IBody2 body = bObj as IBody2;
                if (body == null) continue;
                object[] edges = body.GetEdges() as object[];
                if (edges == null) continue;

                foreach (object eObj in edges)
                {
                    IEdge edge = eObj as IEdge;
                    if (edge == null) continue;
                    try
                    {
                        ICurve curve = edge.GetCurve() as ICurve;
                        if (curve == null || !curve.IsCircle()) continue;

                        double[] cParams = curve.CircleParams as double[];
                        if (cParams == null || cParams.Length < 7) continue;

                        if (Math.Abs(cParams[6] - targetRadiusM) <= tolM)
                        {
                            if (eLat != null && minAbsLatM > 0.0)
                            {
                                double absLat = Math.Abs(cParams[0] * eLat[0] + cParams[1] * eLat[1] + cParams[2] * eLat[2]);
                                if (absLat < minAbsLatM)
                                {
                                    continue;
                                }
                            }
                            if (((IEntity)edge).Select4(true, selData))
                            {
                                count++;
                            }
                        }
                    }
                    catch { }
                }
            }
            return count;
        }

        private int SelectFacePerimeterAndBoreEdges(IModelDoc2 doc, bool axisIsX, double halfThickM, double outerRadiusM, double boreRadiusM)
        {
            doc.ClearSelection2(true);
            IPartDoc part = doc as IPartDoc;
            if (part == null) return 0;

            object[] bodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            if (bodies == null) return 0;

            ISelectionMgr selMgr = (ISelectionMgr)doc.SelectionManager;
            SelectData selData = (SelectData)selMgr.CreateSelectData();
            selData.Mark = 0;

            int count = 0;
            foreach (object bObj in bodies)
            {
                IBody2 body = bObj as IBody2;
                if (body == null) continue;
                object[] edges = body.GetEdges() as object[];
                if (edges == null) continue;

                foreach (object eObj in edges)
                {
                    IEdge edge = eObj as IEdge;
                    if (edge == null) continue;
                    try
                    {
                        ICurve curve = edge.GetCurve() as ICurve;
                        if (curve == null || !curve.IsCircle()) continue;

                        double[] cParams = curve.CircleParams as double[];
                        if (cParams == null || cParams.Length < 7) continue;

                        double r = cParams[6];
                        double centerRad = axisIsX
                            ? Math.Sqrt(cParams[1] * cParams[1] + cParams[2] * cParams[2])
                            : Math.Sqrt(cParams[0] * cParams[0] + cParams[1] * cParams[1]);

                        // Concentric bore edge (R = 10 mm) or outer perimeter edge (R = 60 mm)
                        if (centerRad < 0.001 &&
                            (Math.Abs(r - boreRadiusM) < 0.0005 || Math.Abs(r - outerRadiusM) < 0.0005))
                        {
                            if (((IEntity)edge).Select4(true, selData))
                            {
                                count++;
                            }
                        }
                    }
                    catch { }
                }
            }

            return count;
        }

        private IFeature CreateRevolvedCornerCutAxial(
            ISldWorks app,
            IModelDoc2 doc,
            IFeature sketchPlane,
            double[] boltAxisDir3D,
            double axisStartAxial,
            double axisEndAxial,
            double axialA, double radialA,
            double axialB, double radialB,
            double axialC, double radialC)
        {
            doc.ClearSelection2(true);
            SelectReferencePlane(doc, sketchPlane);
            doc.SketchManager.InsertSketch(true);
            SetSketchDatabaseMode(doc, true);
            try
            {
                ISketch activeSk = doc.SketchManager.ActiveSketch;
                double[] oSk = ModelToSketchPoint(app, activeSk, new double[] { 0.0, 0.0, 0.0 });
                double[] aSk = ModelToSketchPoint(app, activeSk, boltAxisDir3D);
                double dx = aSk[0] - oSk[0];
                double dy = aSk[1] - oSk[1];
                double len = Math.Sqrt(dx * dx + dy * dy);

                if (len < 0.5)
                {
                    // This plane is perpendicular to the bolt axis; exit and skip
                    SetSketchDatabaseMode(doc, false);
                    doc.SketchManager.InsertSketch(true);
                    return null;
                }

                double ux = dx / len;
                double uy = dy / len;
                double vx = -uy;
                double vy = ux;

                Func<double, double, double[]> toSk = (ax, rad) => new double[]
                {
                    oSk[0] + ax * ux + rad * vx,
                    oSk[1] + ax * uy + rad * vy
                };

                double[] a1 = toSk(axisStartAxial, 0.0);
                double[] a2 = toSk(axisEndAxial, 0.0);
                double[] pA = toSk(axialA, radialA);
                double[] pB = toSk(axialB, radialB);
                double[] pC = toSk(axialC, radialC);

                doc.SketchManager.CreateCenterLine(a1[0], a1[1], 0.0, a2[0], a2[1], 0.0);
                doc.SketchManager.CreateLine(pA[0], pA[1], 0.0, pB[0], pB[1], 0.0);
                doc.SketchManager.CreateLine(pB[0], pB[1], 0.0, pC[0], pC[1], 0.0);
                doc.SketchManager.CreateLine(pC[0], pC[1], 0.0, pA[0], pA[1], 0.0);

                SetSketchDatabaseMode(doc, false);
                doc.SketchManager.InsertSketch(true);
            }
            finally
            {
                SetSketchDatabaseMode(doc, false);
            }

            IFeature revSketch = FindLastSketchFeature(doc, null);
            if (revSketch == null) return null;

            doc.ClearSelection2(true);
            revSketch.Select2(false, 0);

            IFeature revCut = doc.FeatureManager.FeatureRevolve2(
                true, true, false, true, false, false,
                (int)swEndConditions_e.swEndCondBlind, 0,
                2.0 * Math.PI, 0.0,
                false, false, 0.0, 0.0,
                0, 0.0, 0.0,
                true, false, true);

            if (revCut != null)
            {
                Logger.Info("RevolveCut created on first call via FeatureRevolve2 on plane " + sketchPlane.Name);
            }
            else
            {
                Logger.Warn("FeatureRevolve2 returned null; falling back to FeatureRevolveCut2 on plane " + sketchPlane.Name);
                doc.ClearSelection2(true);
                revSketch.Select2(false, 0);
                revCut = doc.FeatureManager.FeatureRevolveCut2(
                    2.0 * Math.PI, false, 0.0,
                    (int)swEndConditions_e.swEndCondBlind, 0,
                    false, true, false, false, false);
            }

            if (revCut == null)
            {
                try
                {
                    doc.ClearSelection2(true);
                    revSketch.Select2(false, 0);
                    doc.Extension.DeleteSelection2(0);
                }
                catch { }
            }

            return revCut;
        }

        public void CloseAllDocumentsAndPrepareOutput(string fileName)
        {
            ISldWorks app = GetConnectedApp(true, true);
            try
            {
                app.CloseAllDocuments(true);
                Logger.Info("Closed all open SolidWorks documents silently (IncludeUnsaved=True).");
            }
            catch (Exception ex)
            {
                Logger.Warn("CloseAllDocuments warning: " + ex.Message);
            }

            if (!string.IsNullOrWhiteSpace(fileName))
            {
                string resolvedPath = fileName.Trim();
                if (!Path.IsPathRooted(resolvedPath))
                {
                    resolvedPath = Path.Combine(_defaultOutputDir, resolvedPath);
                }
                resolvedPath = Path.GetFullPath(resolvedPath);
                if (File.Exists(resolvedPath))
                {
                    try
                    {
                        File.Delete(resolvedPath);
                        Logger.Info("Removed previous output file cleanly before new creation: " + resolvedPath);
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn("Could not delete previous output file: " + ex.Message);
                    }
                }
            }
        }

        private IFeature TryCreateThreadSweepCutAxial(
            ISldWorks app,
            IModelDoc2 doc,
            IFeature profilePlane,
            IFeature helixFeat,
            double[] boltAxisDir3D,
            double axial1, double radial1,
            double axial2, double radial2,
            double axial3, double radial3)
        {
            doc.ClearSelection2(true);
            SelectReferencePlane(doc, profilePlane);
            doc.SketchManager.InsertSketch(true);
            doc.SketchManager.AddToDB = true;

            ISketch activeSk = doc.SketchManager.ActiveSketch;
            double[] oSk = ModelToSketchPoint(app, activeSk, new double[] { 0.0, 0.0, 0.0 });
            double[] aSk = ModelToSketchPoint(app, activeSk, boltAxisDir3D);
            double dx = aSk[0] - oSk[0];
            double dy = aSk[1] - oSk[1];
            double len = Math.Sqrt(dx * dx + dy * dy);

            if (len < 0.5)
            {
                doc.SketchManager.AddToDB = false;
                doc.SketchManager.InsertSketch(true);
                return null;
            }

            double ux = dx / len;
            double uy = dy / len;
            double vx = -uy;
            double vy = ux;

            Func<double, double, double[]> toSk = (ax, rad) => new double[]
            {
                oSk[0] + ax * ux + rad * vx,
                oSk[1] + ax * uy + rad * vy
            };

            double[] p1 = toSk(axial1, radial1);
            double[] p2 = toSk(axial2, radial2);
            double[] p3 = toSk(axial3, radial3);

            doc.SketchManager.CreateLine(p1[0], p1[1], 0.0, p2[0], p2[1], 0.0);
            doc.SketchManager.CreateLine(p2[0], p2[1], 0.0, p3[0], p3[1], 0.0);
            doc.SketchManager.CreateLine(p3[0], p3[1], 0.0, p1[0], p1[1], 0.0);

            doc.SketchManager.AddToDB = false;
            doc.SketchManager.InsertSketch(true);

            IFeature profileSketch = FindLastSketchFeature(doc, null);
            if (profileSketch == null) return null;

            doc.ClearSelection2(true);
            profileSketch.Select2(false, 1);
            helixFeat.Select2(true, 4);
            IFeature sweepCut = doc.FeatureManager.InsertCutSwept4(
                false, true, (short)swTwistControlType_e.swTwistControlFollowPath,
                true, true, 0, 0, false, 0.0, 0.0, 0, 0,
                false, true, 0.0, true, false, false, false);

            if (sweepCut != null)
            {
                Logger.Info("SweepCut created on first call via InsertCutSwept4 on plane " + profilePlane.Name);
            }

            if (sweepCut == null)
            {
                try
                {
                    doc.ClearSelection2(true);
                    profileSketch.Select2(false, 0);
                    doc.Extension.DeleteSelection2(0);
                }
                catch { }
            }

            return sweepCut;
        }

        private static double[] ModelToSketchPoint(ISldWorks app, ISketch sketch, double[] modelPt3D)
        {
            try
            {
                IMathUtility mathUtil = (IMathUtility)app.GetMathUtility();
                IMathTransform xform = sketch != null ? sketch.ModelToSketchTransform : null;
                if (mathUtil != null && xform != null)
                {
                    IMathPoint mp = (IMathPoint)mathUtil.CreatePoint(modelPt3D);
                    IMathPoint skPt = (IMathPoint)mp.MultiplyTransform(xform);
                    double[] arr = skPt.ArrayData as double[];
                    if (arr != null && arr.Length >= 2)
                    {
                        return new double[] { arr[0], arr[1], 0.0 };
                    }
                }
            }
            catch
            {
            }
            return new double[] { modelPt3D[0], modelPt3D[1], 0.0 };
        }

        private static double[] BoltPt(bool axisIsX, double axial, double rad1, double rad2)
        {
            if (axisIsX)
            {
                // Bolt axis is X; rad1 is Z (in TopPlane X-Z), rad2 is Y (in FrontPlane X-Y)
                return new double[] { axial, rad2, rad1 };
            }
            // Bolt axis is Z; rad1 is X (in TopPlane X-Z), rad2 is Y (in RightPlane Y-Z)
            return new double[] { rad1, rad2, axial };
        }

        private static bool SelectReferencePlane(IModelDoc2 doc, IFeature planeFeat)
        {
            if (planeFeat == null) return false;
            doc.ClearSelection2(true);
            return planeFeat.Select2(false, 0);
        }

        private IFeature FindLastFeatureByType(IModelDoc2 doc, string typeSubstring)
        {
            IFeature lastMatch = null;
            IFeature feat = (IFeature)doc.FirstFeature();
            while (feat != null)
            {
                string tName = feat.GetTypeName2() ?? "";
                if (tName.IndexOf(typeSubstring, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    lastMatch = feat;
                }
                feat = (IFeature)feat.GetNextFeature();
            }
            return lastMatch;
        }

        private List<Dictionary<string, object>> ExtractFeatureDimensions(IFeature feat)
        {
            var list = new List<Dictionary<string, object>>();
            try
            {
                IDisplayDimension dispDim = (IDisplayDimension)feat.GetFirstDisplayDimension();
                while (dispDim != null)
                {
                    IDimension dim = (IDimension)dispDim.GetDimension2(0);
                    if (dim != null)
                    {
                        var dDict = new Dictionary<string, object>();
                        dDict["name"] = dim.FullName;
                        // Angular vs Linear check: most sketch/extrude dimensions are linear in meters
                        dDict["value_mm"] = MetersToMm(dim.SystemValue);
                        dDict["system_value_m"] = Math.Round(dim.SystemValue, 6);
                        list.Add(dDict);
                    }
                    dispDim = (IDisplayDimension)feat.GetNextDisplayDimension(dispDim);
                }
            }
            catch
            {
            }
            return list;
        }

        private Dictionary<string, object> GetSolidGeometrySummary(IModelDoc2 doc)
        {
            var summary = new Dictionary<string, object>();
            IPartDoc part = doc as IPartDoc;
            if (part == null)
            {
                return summary;
            }

            object bodiesObj = part.GetBodies2((int)swBodyType_e.swSolidBody, true);
            object[] bodies = bodiesObj as object[];
            int bodyCount = bodies != null ? bodies.Length : 0;
            summary["solid_body_count"] = bodyCount;

            if (bodyCount == 0)
            {
                return summary;
            }

            var bodyDetails = new List<Dictionary<string, object>>();
            double globalMinX = double.MaxValue, globalMinY = double.MaxValue, globalMinZ = double.MaxValue;
            double globalMaxX = double.MinValue, globalMaxY = double.MinValue, globalMaxZ = double.MinValue;
            bool hasExactBounds = false;
            double totalMassVolM3 = 0.0;
            double totalMassAreaM2 = 0.0;
            double weightedCx = 0.0, weightedCy = 0.0, weightedCz = 0.0;
            bool hasFastMass = false;

            foreach (object bObj in bodies)
            {
                IBody2 body = bObj as IBody2;
                if (body == null) continue;

                var bDict = new Dictionary<string, object>();
                int faceCount = body.GetFaceCount();
                int edgeCount = body.GetEdgeCount();
                bDict["name"] = body.Name;
                bDict["face_count"] = faceCount;
                bDict["edge_count"] = edgeCount;

                try
                {
                    double[] bmp = body.GetMassProperties(0.0) as double[];
                    if (bmp != null && bmp.Length >= 5 && bmp[3] > 0.0)
                    {
                        hasFastMass = true;
                        totalMassVolM3 += bmp[3];
                        totalMassAreaM2 += bmp[4];
                        weightedCx += bmp[0] * bmp[3];
                        weightedCy += bmp[1] * bmp[3];
                        weightedCz += bmp[2] * bmp[3];
                    }
                }
                catch { }

                double[] box = null;
                try { box = body.GetBodyBox() as double[]; } catch { }

                // Exact vertex bounds for normal parametric parts (<= 400 edges) or when GetBodyBox() is unavailable;
                // large CFD/imported B-Reps (> 400 edges) use GetBodyBox() directly to avoid thousands of COM calls.
                double vMinX = double.MaxValue, vMinY = double.MaxValue, vMinZ = double.MaxValue;
                double vMaxX = double.MinValue, vMaxY = double.MinValue, vMaxZ = double.MinValue;
                int vertexCount = 0;

                if (edgeCount <= 400 || box == null || box.Length < 6)
                {
                    try
                    {
                        object[] edges = body.GetEdges() as object[];
                        if (edges != null)
                        {
                            foreach (object eObj in edges)
                            {
                                IEdge edge = eObj as IEdge;
                                if (edge == null) continue;

                                IVertex sv = edge.GetStartVertex() as IVertex;
                                IVertex ev = edge.GetEndVertex() as IVertex;
                                IVertex[] verts = new IVertex[] { sv, ev };
                                foreach (IVertex v in verts)
                                {
                                    if (v == null) continue;
                                    double[] pt = v.GetPoint() as double[];
                                    if (pt != null && pt.Length >= 3)
                                    {
                                        vertexCount++;
                                        if (pt[0] < vMinX) vMinX = pt[0];
                                        if (pt[1] < vMinY) vMinY = pt[1];
                                        if (pt[2] < vMinZ) vMinZ = pt[2];
                                        if (pt[0] > vMaxX) vMaxX = pt[0];
                                        if (pt[1] > vMaxY) vMaxY = pt[1];
                                        if (pt[2] > vMaxZ) vMaxZ = pt[2];
                                    }
                                }
                            }
                        }
                    }
                    catch
                    {
                    }
                }

                if (vertexCount > 0 && vMaxX >= vMinX)
                {
                    // If the body has curved/cylindrical extensions beyond its vertices (e.g. a bolt shaft),
                    // expand bounds using GetBodyBox() on axes where the cylinder extends further than vertices.
                    if (box != null && box.Length >= 6)
                    {
                        if (box[0] < vMinX - 0.0005) vMinX = Math.Round(box[0], 4);
                        if (box[1] < vMinY - 0.0005) vMinY = Math.Round(box[1], 4);
                        if (box[2] < vMinZ - 0.0005) vMinZ = Math.Round(box[2], 4);
                        if (box[3] > vMaxX + 0.0005) vMaxX = Math.Round(box[3], 4);
                        if (box[4] > vMaxY + 0.0005) vMaxY = Math.Round(box[4], 4);
                        if (box[5] > vMaxZ + 0.0005) vMaxZ = Math.Round(box[5], 4);
                    }

                    double sx = MetersToMm(vMaxX - vMinX);
                    double sy = MetersToMm(vMaxY - vMinY);
                    double sz = MetersToMm(vMaxZ - vMinZ);
                    bDict["size_x_mm"] = sx;
                    bDict["size_y_mm"] = sy;
                    bDict["size_z_mm"] = sz;
                    bDict["min_point_mm"] = new double[] { MetersToMm(vMinX), MetersToMm(vMinY), MetersToMm(vMinZ) };
                    bDict["max_point_mm"] = new double[] { MetersToMm(vMaxX), MetersToMm(vMaxY), MetersToMm(vMaxZ) };

                    if (vMinX < globalMinX) globalMinX = vMinX;
                    if (vMinY < globalMinY) globalMinY = vMinY;
                    if (vMinZ < globalMinZ) globalMinZ = vMinZ;
                    if (vMaxX > globalMaxX) globalMaxX = vMaxX;
                    if (vMaxY > globalMaxY) globalMaxY = vMaxY;
                    if (vMaxZ > globalMaxZ) globalMaxZ = vMaxZ;
                    hasExactBounds = true;
                }
                else if (box != null && box.Length >= 6)
                {
                    double sx = MetersToMm(box[3] - box[0]);
                    double sy = MetersToMm(box[4] - box[1]);
                    double sz = MetersToMm(box[5] - box[2]);
                    bDict["size_x_mm"] = sx;
                    bDict["size_y_mm"] = sy;
                    bDict["size_z_mm"] = sz;
                    bDict["min_point_mm"] = new double[] { MetersToMm(box[0]), MetersToMm(box[1]), MetersToMm(box[2]) };
                    bDict["max_point_mm"] = new double[] { MetersToMm(box[3]), MetersToMm(box[4]), MetersToMm(box[5]) };

                    if (box[0] < globalMinX) globalMinX = box[0];
                    if (box[1] < globalMinY) globalMinY = box[1];
                    if (box[2] < globalMinZ) globalMinZ = box[2];
                    if (box[3] > globalMaxX) globalMaxX = box[3];
                    if (box[4] > globalMaxY) globalMaxY = box[4];
                    if (box[5] > globalMaxZ) globalMaxZ = box[5];
                    hasExactBounds = true;
                }

                bodyDetails.Add(bDict);
            }

            summary["bodies"] = bodyDetails;

            if (hasExactBounds)
            {
                summary["exact_size_x_mm"] = MetersToMm(globalMaxX - globalMinX);
                summary["exact_size_y_mm"] = MetersToMm(globalMaxY - globalMinY);
                summary["exact_size_z_mm"] = MetersToMm(globalMaxZ - globalMinZ);
            }

            // Mass properties (fast IBody2.GetMassProperties first, IMassProperty fallback)
            if (hasFastMass && totalMassVolM3 > 0.0)
            {
                summary["volume_mm3"] = Math.Round(totalMassVolM3 * 1e9, 2);
                summary["surface_area_mm2"] = Math.Round(totalMassAreaM2 * 1e6, 2);
                summary["center_of_mass_mm"] = new double[]
                {
                    MetersToMm(weightedCx / totalMassVolM3),
                    MetersToMm(weightedCy / totalMassVolM3),
                    MetersToMm(weightedCz / totalMassVolM3)
                };
            }
            else
            {
                try
                {
                    IMassProperty mp = (IMassProperty)doc.Extension.CreateMassProperty();
                    if (mp != null)
                    {
                        mp.UseSystemUnits = true; // Meters, kilograms
                        summary["volume_mm3"] = Math.Round(mp.Volume * 1e9, 2);
                        summary["surface_area_mm2"] = Math.Round(mp.SurfaceArea * 1e6, 2);
                        double[] com = mp.CenterOfMass as double[];
                        if (com != null && com.Length >= 3)
                        {
                            summary["center_of_mass_mm"] = new double[]
                            {
                                MetersToMm(com[0]),
                                MetersToMm(com[1]),
                                MetersToMm(com[2])
                            };
                        }
                    }
                }
                catch
                {
                }
            }

            return summary;
        }

        private static bool IsCanonicalPlaneAlias(string requestedPlane)
        {
            if (string.IsNullOrWhiteSpace(requestedPlane)) return false;
            string lower = requestedPlane.Trim().ToLowerInvariant();
            return lower == "front" || lower == "front plane" || lower.Contains("on duzlem") || lower.Contains("ön düzlem") || lower == "ön" || lower == "on" || lower == "xy" || lower == "1"
                || lower == "top" || lower == "top plane" || lower.Contains("ust duzlem") || lower.Contains("üst düzlem") || lower == "üst" || lower == "ust" || lower == "xz" || lower == "2"
                || lower == "right" || lower == "right plane" || lower.Contains("sag duzlem") || lower.Contains("sağ düzlem") || lower == "sağ" || lower == "sag" || lower == "yz" || lower == "3";
        }

        private IFeature ResolveRefPlaneFromList(List<IFeature> refPlanes, string requestedPlane, out string resolvedName, bool allowFallbackToFirst)
        {
            resolvedName = "";
            string req = (requestedPlane ?? "Front").Trim();

            if (refPlanes == null || refPlanes.Count == 0)
            {
                return null;
            }

            // 1. Direct name match first (supports custom planes in any language)
            foreach (IFeature pf in refPlanes)
            {
                if (string.Equals(pf.Name, req, StringComparison.OrdinalIgnoreCase))
                {
                    resolvedName = pf.Name;
                    return pf;
                }
            }

            // 2. Canonical plane mapping (English, Turkish, XY/XZ/YZ, 1/2/3)
            string lower = req.ToLowerInvariant();
            int targetIndex = -1;
            if (lower == "front" || lower == "front plane" || lower.Contains("on duzlem") || lower.Contains("ön düzlem") || lower == "ön" || lower == "on" || lower == "xy" || lower == "1")
            {
                targetIndex = 0;
            }
            else if (lower == "top" || lower == "top plane" || lower.Contains("ust duzlem") || lower.Contains("üst düzlem") || lower == "üst" || lower == "ust" || lower == "xz" || lower == "2")
            {
                targetIndex = 1;
            }
            else if (lower == "right" || lower == "right plane" || lower.Contains("sag duzlem") || lower.Contains("sağ düzlem") || lower == "sağ" || lower == "sag" || lower == "yz" || lower == "3")
            {
                targetIndex = 2;
            }

            if (targetIndex >= 0 && targetIndex < refPlanes.Count)
            {
                resolvedName = refPlanes[targetIndex].Name;
                return refPlanes[targetIndex];
            }

            if (allowFallbackToFirst)
            {
                resolvedName = refPlanes[0].Name;
                return refPlanes[0];
            }

            return null;
        }

        private IFeature FindReferencePlane(IModelDoc2 doc, string requestedPlane, out string resolvedName)
        {
            return FindReferencePlane(doc, requestedPlane, out resolvedName, true);
        }

        private IFeature FindReferencePlane(IModelDoc2 doc, string requestedPlane, out string resolvedName, bool allowFallbackToFirst)
        {
            var refPlanes = new List<IFeature>();
            IFeature feat = (IFeature)doc.FirstFeature();
            while (feat != null)
            {
                if (string.Equals(feat.GetTypeName2(), "RefPlane", StringComparison.OrdinalIgnoreCase))
                {
                    refPlanes.Add(feat);
                }
                feat = (IFeature)feat.GetNextFeature();
            }

            return ResolveRefPlaneFromList(refPlanes, requestedPlane, out resolvedName, allowFallbackToFirst);
        }

        private IFeature FindComponentRefPlane(IComponent2 comp, string requestedPlane, out string resolvedName)
        {
            var refPlanes = new List<IFeature>();
            IFeature feat = (IFeature)comp.FirstFeature();
            while (feat != null)
            {
                if (string.Equals(feat.GetTypeName2(), "RefPlane", StringComparison.OrdinalIgnoreCase))
                {
                    refPlanes.Add(feat);
                }
                feat = (IFeature)feat.GetNextFeature();
            }

            bool allowFallback = string.IsNullOrWhiteSpace(requestedPlane) || IsCanonicalPlaneAlias(requestedPlane);
            return ResolveRefPlaneFromList(refPlanes, requestedPlane, out resolvedName, allowFallback);
        }

        private IFeature FindLastSketchFeature(IModelDoc2 doc, string specificSketchName)
        {
            IFeature lastSketch = null;
            IFeature feat = (IFeature)doc.FirstFeature();
            while (feat != null)
            {
                string tName = feat.GetTypeName2();
                if (string.Equals(tName, "ProfileFeature", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(tName, "3DProfileFeature", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrEmpty(specificSketchName))
                    {
                        if (string.Equals(feat.Name, specificSketchName, StringComparison.OrdinalIgnoreCase))
                        {
                            return feat;
                        }
                    }
                    else
                    {
                        lastSketch = feat;
                    }
                }
                feat = (IFeature)feat.GetNextFeature();
            }
            return lastSketch;
        }

        private static void SetSketchDatabaseMode(IModelDoc2 doc, bool enableDatabaseMode)
        {
            if (doc == null || doc.SketchManager == null) return;
            try { doc.SketchManager.AddToDB = enableDatabaseMode; } catch { }
            try { doc.SketchManager.DisplayWhenAdded = !enableDatabaseMode; } catch { }
        }

        private static void FreezeViewportAndTree(IModelDoc2 doc, out IFeatureManager featMgr, out IModelView modView)
        {
            featMgr = doc != null ? doc.FeatureManager : null;
            modView = doc != null ? doc.ActiveView as IModelView : null;
            if (modView != null)
            {
                try { modView.EnableGraphicsUpdate = false; } catch { }
            }
            if (featMgr != null)
            {
                try { featMgr.EnableFeatureTree = false; } catch { }
            }
        }

        private static void RestoreViewportAndTree(IFeatureManager featMgr, IModelView modView)
        {
            if (featMgr != null)
            {
                try { featMgr.EnableFeatureTree = true; } catch { }
            }
            if (modView != null)
            {
                try { modView.EnableGraphicsUpdate = true; } catch { }
                try { modView.GraphicsRedraw(null); } catch { }
            }
        }

        private sealed class EdgeCandidate
        {
            public IEdge Edge;
            public double[] MidpointM;
            public bool IsSharp;
            public bool Selected;
        }

        private static IFeature InvokeFeatureRevolve2(IModelDoc2 doc, bool reverseDir, double angleRad, bool merge)
        {
            return doc.FeatureManager.FeatureRevolve2(
                true,                                    // SingleDir
                true,                                    // IsSolid
                false,                                   // IsThin
                false,                                   // IsCut
                reverseDir,                              // ReverseDir
                false,                                   // BothDirectionUpToSameEntity
                (int)swEndConditions_e.swEndCondBlind,   // Dir1Type
                0,                                       // Dir2Type
                angleRad,                                // Dir1Angle
                0.0,                                     // Dir2Angle
                false,                                   // OffsetReverse1
                false,                                   // OffsetReverse2
                0.0,                                     // OffsetDistance1
                0.0,                                     // OffsetDistance2
                0,                                       // ThinType
                0.0,                                     // ThinThickness1
                0.0,                                     // ThinThickness2
                merge,                                   // Merge
                false,                                   // UseFeatScope
                true                                     // UseAutoSelect
            );
        }

        private static bool ResolveRevolveAxisTarget(
            IModelDoc2 doc,
            IFeature sketchFeat,
            string targetSketchName,
            string axisName,
            out string resolvedDesc,
            out bool axisIsInternal,
            out IFeature axisRefFeat,
            out ISketchSegment axisSeg,
            out string axisSegFullId)
        {
            resolvedDesc = "";
            axisIsInternal = false;
            axisRefFeat = null;
            axisSeg = null;
            axisSegFullId = null;

            string req = (axisName ?? "").Trim();
            bool wantFirstCenterline = string.IsNullOrEmpty(req)
                || string.Equals(req, "centerline", StringComparison.OrdinalIgnoreCase)
                || string.Equals(req, "first_centerline", StringComparison.OrdinalIgnoreCase);

            // 1. Check RefAxis features in document when explicit axis_name is given
            if (!wantFirstCenterline)
            {
                IFeature f = (IFeature)doc.FirstFeature();
                while (f != null)
                {
                    if (string.Equals(f.GetTypeName2(), "RefAxis", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(f.Name, req, StringComparison.OrdinalIgnoreCase))
                    {
                        axisRefFeat = f;
                        resolvedDesc = f.Name + " (RefAxis)";
                        return true;
                    }
                    f = (IFeature)f.GetNextFeature();
                }
            }

            // 2. Check sketch line segments (first centerline, or explicit segment name / localized alias)
            ISketch sk = sketchFeat != null ? sketchFeat.GetSpecificFeature2() as ISketch : null;
            if (sk != null)
            {
                string reqShort = req;
                int atIdx = req.IndexOf('@');
                if (atIdx >= 0) reqShort = req.Substring(0, atIdx).Trim();

                object[] segs = sk.GetSketchSegments() as object[];
                if (segs != null)
                {
                    int lineOrdinal = 0;
                    ISketchSegment firstConstructionLine = null;
                    foreach (object sObj in segs)
                    {
                        ISketchSegment seg = sObj as ISketchSegment;
                        if (seg == null) continue;
                        if (seg.GetType() != (int)swSketchSegments_e.swSketchLINE) continue;

                        lineOrdinal++;
                        string segName = "";
                        try { segName = seg.GetName() ?? ""; } catch { }

                        if (firstConstructionLine == null && seg.ConstructionGeometry)
                        {
                            firstConstructionLine = seg;
                        }

                        if (!wantFirstCenterline)
                        {
                            bool match = string.Equals(segName, req, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(segName, reqShort, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(segName + "@" + targetSketchName, req, StringComparison.OrdinalIgnoreCase)
                                || string.Equals("Line" + lineOrdinal, reqShort, StringComparison.OrdinalIgnoreCase)
                                || string.Equals("Çizgi" + lineOrdinal, reqShort, StringComparison.OrdinalIgnoreCase);
                            if (match)
                            {
                                axisSeg = seg;
                                axisIsInternal = true;
                                axisSegFullId = string.IsNullOrEmpty(segName) ? req : (segName + "@" + targetSketchName);
                                resolvedDesc = axisSegFullId;
                                return true;
                            }
                        }
                    }

                    if (wantFirstCenterline && firstConstructionLine != null)
                    {
                        string clName = "";
                        try { clName = firstConstructionLine.GetName() ?? ""; } catch { }
                        axisSeg = firstConstructionLine;
                        axisIsInternal = true;
                        axisSegFullId = string.IsNullOrEmpty(clName) ? targetSketchName : (clName + "@" + targetSketchName);
                        resolvedDesc = axisSegFullId + " (centerline)";
                        return true;
                    }
                }
            }

            // 3. Direct SelectByID2 fallback for external sketch segments / edges / named axes
            if (!wantFirstCenterline)
            {
                resolvedDesc = req;
                axisSegFullId = req;
                return doc.Extension.SelectByID2(req, "EXTSKETCHSEGMENT", 0.0, 0.0, 0.0, false, 4, null, 0)
                    || doc.Extension.SelectByID2(req, "AXIS", 0.0, 0.0, 0.0, false, 4, null, 0)
                    || doc.Extension.SelectByID2(req, "EDGE", 0.0, 0.0, 0.0, false, 4, null, 0);
            }

            return false;
        }

        private static bool SelectResolvedRevolveAxis(
            IModelDoc2 doc,
            IFeature axisRefFeat,
            ISketchSegment axisSeg,
            string axisSegFullId,
            string rawAxisName,
            int mark,
            bool append)
        {
            ISelectionMgr selMgr = (ISelectionMgr)doc.SelectionManager;
            SelectData sd = selMgr.CreateSelectData();
            if (sd != null) sd.Mark = mark;

            int beforeCount = selMgr.GetSelectedObjectCount2(-1);

            if (axisRefFeat != null)
            {
                if (doc.Extension.SelectByID2(axisRefFeat.Name, "AXIS", 0.0, 0.0, 0.0, append, mark, null, 0))
                {
                    return true;
                }
                if (axisRefFeat.Select2(append, mark))
                {
                    return selMgr.GetSelectedObjectCount2(-1) > beforeCount;
                }
                return false;
            }

            if (axisSeg != null)
            {
                if (!string.IsNullOrEmpty(axisSegFullId)
                    && doc.Extension.SelectByID2(axisSegFullId, "EXTSKETCHSEGMENT", 0.0, 0.0, 0.0, append, mark, null, 0))
                {
                    return true;
                }
                if (axisSeg.Select4(append, sd) && selMgr.GetSelectedObjectCount2(-1) > beforeCount)
                {
                    return true;
                }
                if (axisSeg.SelectByMark(append, mark) && selMgr.GetSelectedObjectCount2(-1) > beforeCount)
                {
                    return true;
                }
                return false;
            }

            if (!string.IsNullOrWhiteSpace(rawAxisName))
            {
                string req = rawAxisName.Trim();
                return doc.Extension.SelectByID2(req, "EXTSKETCHSEGMENT", 0.0, 0.0, 0.0, append, mark, null, 0)
                    || doc.Extension.SelectByID2(req, "AXIS", 0.0, 0.0, 0.0, append, mark, null, 0)
                    || doc.Extension.SelectByID2(req, "EDGE", 0.0, 0.0, 0.0, append, mark, null, 0);
            }

            return false;
        }

        private List<EdgeCandidate> CollectBodyEdgeCandidates(IModelDoc2 doc, bool evaluateAngles = true)
        {
            var candidates = new List<EdgeCandidate>();
            IPartDoc part = doc as IPartDoc;
            if (part == null) return candidates;

            object[] bodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            if (bodies == null) return candidates;

            int processed = 0;
            foreach (object bObj in bodies)
            {
                IBody2 body = bObj as IBody2;
                if (body == null) continue;
                object[] edges = body.GetEdges() as object[];
                if (edges == null) continue;

                foreach (object eObj in edges)
                {
                    if ((processed & 127) == 0) ThrowIfCancelled();
                    processed++;
                    IEdge edge = eObj as IEdge;
                    if (edge == null) continue;

                    double[] midM = ComputeEdgeMidpointMeters(edge);
                    if (midM == null) continue;

                    var cand = new EdgeCandidate();
                    cand.Edge = edge;
                    cand.MidpointM = midM;
                    cand.IsSharp = evaluateAngles ? IsSharpSolidEdge(edge, midM) : true;
                    cand.Selected = false;
                    candidates.Add(cand);
                }
            }
            return candidates;
        }

        private static double[] ComputeEdgeMidpointMeters(IEdge edge)
        {
            if (edge == null) return null;
            try
            {
                ICurve curve = edge.GetCurve() as ICurve;
                ICurveParamData cpd = edge.GetCurveParams3() as ICurveParamData;
                if (curve != null && cpd != null)
                {
                    double uMid = 0.5 * (cpd.UMinValue + cpd.UMaxValue);
                    double[] eval = curve.Evaluate2(uMid, 0) as double[];
                    if (eval != null && eval.Length >= 3)
                    {
                        return new double[] { eval[0], eval[1], eval[2] };
                    }
                }
            }
            catch { }

            try
            {
                double[] cp2 = edge.GetCurveParams2() as double[];
                if (cp2 != null && cp2.Length >= 6)
                {
                    return new double[]
                    {
                        0.5 * (cp2[0] + cp2[3]),
                        0.5 * (cp2[1] + cp2[4]),
                        0.5 * (cp2[2] + cp2[5])
                    };
                }
            }
            catch { }

            return null;
        }

        private static bool IsSharpSolidEdge(IEdge edge, double[] midM)
        {
            if (edge == null || midM == null) return false;
            try
            {
                object[] adjFaces = edge.GetTwoAdjacentFaces2() as object[];
                if (adjFaces == null || adjFaces.Length < 2) return false;

                IFace2 f1 = adjFaces[0] as IFace2;
                IFace2 f2 = adjFaces[1] as IFace2;
                if (f1 == null || f2 == null) return false;
                if (object.ReferenceEquals(f1, f2)) return false;

                double[] n1 = EvaluateFaceNormalAtPoint(f1, midM);
                double[] n2 = EvaluateFaceNormalAtPoint(f2, midM);
                if (n1 == null || n2 == null) return true;

                double dot = n1[0] * n2[0] + n1[1] * n2[1] + n1[2] * n2[2];
                // Sharp if outward normals differ by more than ~5 deg (dot < 0.996)
                return dot < 0.996;
            }
            catch
            {
                return true;
            }
        }

        private static double[] EvaluateFaceNormalAtPoint(IFace2 face, double[] ptM)
        {
            if (face == null) return null;
            try
            {
                ISurface surf = face.GetSurface() as ISurface;
                if (surf != null && ptM != null && ptM.Length >= 3)
                {
                    double[] eval = surf.EvaluateAtPoint(ptM[0], ptM[1], ptM[2]) as double[];
                    if (eval != null && eval.Length >= 3)
                    {
                        double sign = face.FaceInSurfaceSense() ? -1.0 : 1.0;
                        double[] n = new double[] { sign * eval[0], sign * eval[1], sign * eval[2] };
                        Normalize3D(n);
                        return n;
                    }
                }
            }
            catch { }

            try
            {
                double[] fn = face.Normal as double[];
                if (fn != null && fn.Length >= 3)
                {
                    double[] n = new double[] { fn[0], fn[1], fn[2] };
                    Normalize3D(n);
                    return n;
                }
            }
            catch { }

            return null;
        }

        private static void ReselectEdgeCandidates(IModelDoc2 doc, List<EdgeCandidate> chosenEdges, SelectData selData)
        {
            doc.ClearSelection2(true);
            foreach (EdgeCandidate cand in chosenEdges)
            {
                if (cand != null && cand.Edge != null)
                {
                    ((IEntity)cand.Edge).Select4(true, selData);
                }
            }
        }

        private static void SelectEdgesForFeature(
            IModelDoc2 doc,
            ISelectionMgr selMgr,
            SelectData selData,
            List<EdgeCandidate> candidates,
            List<double[]> edgeCoordinatesMm,
            bool selectAllSharpEdges,
            out List<Dictionary<string, object>> matchedEdges,
            out List<EdgeCandidate> chosenEdges)
        {
            matchedEdges = new List<Dictionary<string, object>>();
            chosenEdges = new List<EdgeCandidate>();
            bool hasCoords = edgeCoordinatesMm != null && edgeCoordinatesMm.Count > 0;

            doc.ClearSelection2(true);

            if (hasCoords)
            {
                foreach (double[] coordMm in edgeCoordinatesMm)
                {
                    if (coordMm == null || coordMm.Length < 3) continue;
                    double txM = MmToMeters(coordMm[0]);
                    double tyM = MmToMeters(coordMm[1]);
                    double tzM = MmToMeters(coordMm[2]);

                    EdgeCandidate best = null;
                    double bestDistM = double.MaxValue;
                    foreach (EdgeCandidate cand in candidates)
                    {
                        if (cand.MidpointM == null) continue;
                        double dx = cand.MidpointM[0] - txM;
                        double dy = cand.MidpointM[1] - tyM;
                        double dz = cand.MidpointM[2] - tzM;
                        double d = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                        if (d < bestDistM)
                        {
                            bestDistM = d;
                            best = cand;
                        }
                    }

                    if (best != null)
                    {
                        bool selOk = true;
                        if (!best.Selected)
                        {
                            selOk = ((IEntity)best.Edge).Select4(true, selData);
                            if (selOk)
                            {
                                best.Selected = true;
                                chosenEdges.Add(best);
                            }
                        }

                        var mInfo = new Dictionary<string, object>();
                        mInfo["requested_mm"] = new double[]
                        {
                            Math.Round(coordMm[0], 4),
                            Math.Round(coordMm[1], 4),
                            Math.Round(coordMm[2], 4)
                        };
                        mInfo["midpoint_mm"] = new double[]
                        {
                            MetersToMm(best.MidpointM[0]),
                            MetersToMm(best.MidpointM[1]),
                            MetersToMm(best.MidpointM[2])
                        };
                        mInfo["distance_mm"] = MetersToMm(bestDistM);
                        mInfo["is_sharp"] = best.IsSharp;
                        mInfo["selected"] = best.Selected && selOk;
                        matchedEdges.Add(mInfo);
                    }
                }
            }

            if (selectAllSharpEdges)
            {
                foreach (EdgeCandidate cand in candidates)
                {
                    if (!cand.IsSharp || cand.Selected) continue;
                    if (((IEntity)cand.Edge).Select4(true, selData))
                    {
                        cand.Selected = true;
                        chosenEdges.Add(cand);
                    }
                }
            }

            int selCount = selMgr.GetSelectedObjectCount2(-1);
            if (chosenEdges.Count == 0 || selCount == 0)
            {
                doc.ClearSelection2(true);
                throw new InvalidOperationException("Belirtilen koordinatlar veya keskin kenar filtresi ile hicbir B-Rep kenari secilemedi.");
            }
        }

        private static List<Dictionary<string, object>> CollectRebuildErrors(IModelDoc2 doc)
        {
            var rebuildErrors = new List<Dictionary<string, object>>();
            if (doc == null) return rebuildErrors;
            try
            {
                IFeature fCheck = (IFeature)doc.FirstFeature();
                while (fCheck != null)
                {
                    bool fw = false;
                    int fc = 0;
                    try { fc = fCheck.GetErrorCode2(out fw); } catch { }
                    if (fc != 0 && !fw)
                    {
                        var re = new Dictionary<string, object>();
                        re["feature_name"] = fCheck.Name;
                        re["feature_type"] = fCheck.GetTypeName2();
                        re["error_code"] = fc;
                        rebuildErrors.Add(re);
                    }
                    fCheck = (IFeature)fCheck.GetNextFeature();
                }
            }
            catch { }
            return rebuildErrors;
        }

        private static IFeature FindFeatureByName(IModelDoc2 doc, string featureName)
        {
            if (doc == null || string.IsNullOrWhiteSpace(featureName)) return null;
            string req = featureName.Trim();
            IFeature f = (IFeature)doc.FirstFeature();
            while (f != null)
            {
                if (string.Equals(f.Name, req, StringComparison.OrdinalIgnoreCase))
                {
                    return f;
                }
                f = (IFeature)f.GetNextFeature();
            }
            return null;
        }

        private bool SelectAxisOrDirectionForFeature(
            IModelDoc2 doc,
            string rawSpec,
            int mark,
            bool allowPlaneForDirection,
            out string resolvedDesc)
        {
            resolvedDesc = "";
            ISelectionMgr selMgr = (ISelectionMgr)doc.SelectionManager;
            SelectData sd = selMgr.CreateSelectData();
            if (sd != null) sd.Mark = mark;
            int beforeCount = selMgr.GetSelectedObjectCount2(-1);

            string req = (rawSpec ?? "").Trim();
            bool wantAutoAxis = string.IsNullOrEmpty(req) || string.Equals(req, "cylinder", StringComparison.OrdinalIgnoreCase);

            if (!wantAutoAxis)
            {
                // 1. Check RefAxis features
                IFeature exactFeat = FindFeatureByName(doc, req);
                if (exactFeat != null && string.Equals(exactFeat.GetTypeName2(), "RefAxis", StringComparison.OrdinalIgnoreCase))
                {
                    resolvedDesc = exactFeat.Name + " (RefAxis)";
                    if (doc.Extension.SelectByID2(exactFeat.Name, "AXIS", 0.0, 0.0, 0.0, true, mark, null, 0)) return true;
                    if (exactFeat.Select2(true, mark) && selMgr.GetSelectedObjectCount2(-1) > beforeCount) return true;
                }

                // 2. Check Plane (including X->Right, Y->Top, Z->Front normal directions) when linear direction allowed
                if (allowPlaneForDirection)
                {
                    string planeQuery = req;
                    if (string.Equals(req, "X", StringComparison.OrdinalIgnoreCase) || string.Equals(req, "X_AXIS", StringComparison.OrdinalIgnoreCase))
                        planeQuery = "Right";
                    else if (string.Equals(req, "Y", StringComparison.OrdinalIgnoreCase) || string.Equals(req, "Y_AXIS", StringComparison.OrdinalIgnoreCase))
                        planeQuery = "Top";
                    else if (string.Equals(req, "Z", StringComparison.OrdinalIgnoreCase) || string.Equals(req, "Z_AXIS", StringComparison.OrdinalIgnoreCase))
                        planeQuery = "Front";

                    string planeResolvedName;
                    bool allowFb = IsCanonicalPlaneAlias(planeQuery);
                    IFeature planeFeat = FindReferencePlane(doc, planeQuery, out planeResolvedName, allowFb);
                    if (planeFeat != null)
                    {
                        resolvedDesc = planeResolvedName + " (RefPlane)";
                        if (doc.Extension.SelectByID2(planeFeat.Name, "PLANE", 0.0, 0.0, 0.0, true, mark, null, 0)) return true;
                        if (planeFeat.Select2(true, mark) && selMgr.GetSelectedObjectCount2(-1) > beforeCount) return true;
                    }
                }

                // 3. Direct SelectByID2 candidates (AXIS, EXTSKETCHSEGMENT, EDGE, PLANE)
                string[] typesToTry = allowPlaneForDirection
                    ? new string[] { "AXIS", "EXTSKETCHSEGMENT", "EDGE", "PLANE", "" }
                    : new string[] { "AXIS", "EXTSKETCHSEGMENT", "EDGE", "" };
                foreach (string t in typesToTry)
                {
                    if (doc.Extension.SelectByID2(req, t, 0.0, 0.0, 0.0, true, mark, null, 0))
                    {
                        resolvedDesc = req;
                        return true;
                    }
                }

                // 4. Fallback: sketch segment in latest/named sketch (handles "Line1@Çizim1" or "Line1" localized)
                IFeature targetSk = null;
                int atIdx = req.IndexOf('@');
                if (atIdx >= 0)
                {
                    string skName = req.Substring(atIdx + 1).Trim();
                    targetSk = FindLastSketchFeature(doc, skName);
                }
                else
                {
                    targetSk = FindLastSketchFeature(doc, null);
                }
                if (targetSk != null)
                {
                    string dummyDesc;
                    bool dummyInternal;
                    IFeature dummyRef;
                    ISketchSegment segFound;
                    string segFullId;
                    if (ResolveRevolveAxisTarget(doc, targetSk, targetSk.Name, req, out dummyDesc, out dummyInternal, out dummyRef, out segFound, out segFullId)
                        && segFound != null)
                    {
                        resolvedDesc = dummyDesc;
                        return SelectResolvedRevolveAxis(doc, dummyRef, segFound, segFullId, req, mark, true);
                    }
                }
            }

            // 5. Auto circular axis fallback: RefAxis or largest cylindrical face on solid bodies
            if (!allowPlaneForDirection && wantAutoAxis)
            {
                IFeature f = (IFeature)doc.FirstFeature();
                while (f != null)
                {
                    if (string.Equals(f.GetTypeName2(), "RefAxis", StringComparison.OrdinalIgnoreCase))
                    {
                        resolvedDesc = f.Name + " (RefAxis)";
                        if (doc.Extension.SelectByID2(f.Name, "AXIS", 0.0, 0.0, 0.0, true, mark, null, 0)) return true;
                        if (f.Select2(true, mark) && selMgr.GetSelectedObjectCount2(-1) > beforeCount) return true;
                    }
                    f = (IFeature)f.GetNextFeature();
                }

                IPartDoc part = doc as IPartDoc;
                if (part != null)
                {
                    object[] bodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
                    IFace2 bestCyl = null;
                    double bestRadiusM = -1.0;
                    if (bodies != null)
                    {
                        foreach (object bObj in bodies)
                        {
                            IBody2 body = bObj as IBody2;
                            if (body == null) continue;
                            IFace2 face = (IFace2)body.GetFirstFace();
                            while (face != null)
                            {
                                ISurface surf = face.GetSurface() as ISurface;
                                if (surf != null && surf.IsCylinder())
                                {
                                    double[] cp = surf.CylinderParams as double[];
                                    double r = (cp != null && cp.Length >= 7) ? cp[6] : 0.0;
                                    if (r > bestRadiusM)
                                    {
                                        bestRadiusM = r;
                                        bestCyl = face;
                                    }
                                }
                                face = (IFace2)face.GetNextFace();
                            }
                        }
                    }
                    if (bestCyl != null && ((IEntity)bestCyl).Select4(true, sd) && selMgr.GetSelectedObjectCount2(-1) > beforeCount)
                    {
                        resolvedDesc = string.Format(CultureInfo.InvariantCulture, "CylinderFace(D={0:0.##}mm)", bestRadiusM * 2000.0);
                        return true;
                    }
                }
            }

            return false;
        }

        private static void DrawAnalyticalSketchContour2D(
            IModelDoc2 doc,
            double[][] skPtsM,
            double[] radiiM,
            bool closed,
            double minFilletM,
            double minEdgeLenForFilletM,
            out int lineCount,
            out int arcCount)
        {
            lineCount = 0;
            arcCount = 0;
            if (doc == null || skPtsM == null) return;

            int n = skPtsM.Length;
            if (n < 2) return;

            double[][] tIn = new double[n][];
            double[][] tOut = new double[n][];
            double[][] arcCenter = new double[n][];
            double[][] arcMid = new double[n][];
            bool[] hasArc = new bool[n];

            for (int i = 0; i < n; i++)
            {
                double[] pCurr = skPtsM[i];
                tIn[i] = new double[] { pCurr[0], pCurr[1] };
                tOut[i] = new double[] { pCurr[0], pCurr[1] };
                arcCenter[i] = new double[] { pCurr[0], pCurr[1] };
                arcMid[i] = new double[] { pCurr[0], pCurr[1] };
                hasArc[i] = false;

                if (!closed && (i == 0 || i == n - 1)) continue;
                if (radiiM == null || i >= radiiM.Length || radiiM[i] <= minFilletM) continue;

                double[] pPrev = skPtsM[(i - 1 + n) % n];
                double[] pNext = skPtsM[(i + 1) % n];

                double vInX = pPrev[0] - pCurr[0];
                double vInY = pPrev[1] - pCurr[1];
                double lenIn = Math.Sqrt(vInX * vInX + vInY * vInY);

                double vOutX = pNext[0] - pCurr[0];
                double vOutY = pNext[1] - pCurr[1];
                double lenOut = Math.Sqrt(vOutX * vOutX + vOutY * vOutY);

                if (lenIn < minEdgeLenForFilletM || lenOut < minEdgeLenForFilletM) continue;

                double uInX = vInX / lenIn;
                double uInY = vInY / lenIn;
                double uOutX = vOutX / lenOut;
                double uOutY = vOutY / lenOut;

                double dot = uInX * uOutX + uInY * uOutY;
                if (dot > 0.999) dot = 0.999;
                if (dot < -0.999) dot = -0.999;

                double theta = Math.Acos(dot);
                if (theta < 0.08 || theta > Math.PI - 0.08) continue;

                double halfTheta = 0.5 * theta;
                double tanHalf = Math.Tan(halfTheta);
                double sinHalf = Math.Sin(halfTheta);
                if (tanHalf < 1e-4 || sinHalf < 1e-4) continue;

                double d = radiiM[i] / tanHalf;
                double dMax = 0.42 * Math.Min(lenIn, lenOut);
                if (d > dMax) d = dMax;

                double rEff = d * tanHalf;
                if (rEff < minFilletM) continue;

                double bX = uInX + uOutX;
                double bY = uInY + uOutY;
                double bLen = Math.Sqrt(bX * bX + bY * bY);
                if (bLen < 1e-5) continue;

                double buX = bX / bLen;
                double buY = bY / bLen;
                double h = rEff / sinHalf;
                double cx = pCurr[0] + h * buX;
                double cy = pCurr[1] + h * buY;

                tIn[i] = new double[] { pCurr[0] + d * uInX, pCurr[1] + d * uInY };
                tOut[i] = new double[] { pCurr[0] + d * uOutX, pCurr[1] + d * uOutY };
                arcCenter[i] = new double[] { cx, cy };
                arcMid[i] = new double[] { cx - rEff * buX, cy - rEff * buY };
                hasArc[i] = true;
            }

            int edgeStart = closed ? 0 : 1;
            for (int i = edgeStart; i < n; i++)
            {
                double[] prevOut = tOut[(i - 1 + n) % n];
                double[] currIn = tIn[i];
                double segDx = currIn[0] - prevOut[0];
                double segDy = currIn[1] - prevOut[1];
                if (Math.Sqrt(segDx * segDx + segDy * segDy) > 1e-5)
                {
                    object lineObj = doc.SketchManager.CreateLine(prevOut[0], prevOut[1], 0.0, currIn[0], currIn[1], 0.0);
                    if (lineObj != null) lineCount++;
                }

                if (hasArc[i])
                {
                    double[] currOut = tOut[i];
                    double[] c = arcCenter[i];
                    double[] mid = arcMid[i];
                    double cross = (currIn[0] - c[0]) * (currOut[1] - c[1]) - (currIn[1] - c[1]) * (currOut[0] - c[0]);
                    short dir = (short)(cross >= 0.0 ? 1 : -1);
                    object arcObj = doc.SketchManager.CreateArc(
                        c[0], c[1], 0.0,
                        currIn[0], currIn[1], 0.0,
                        currOut[0], currOut[1], 0.0,
                        dir);
                    if (arcObj == null)
                    {
                        arcObj = doc.SketchManager.Create3PointArc(
                            currIn[0], currIn[1], 0.0,
                            mid[0], mid[1], 0.0,
                            currOut[0], currOut[1], 0.0);
                    }
                    if (arcObj != null)
                    {
                        arcCount++;
                    }
                    else
                    {
                        object fallbackLine = doc.SketchManager.CreateLine(currIn[0], currIn[1], 0.0, currOut[0], currOut[1], 0.0);
                        if (fallbackLine != null) lineCount++;
                    }
                }
            }
        }

        private string ResolvePartTemplatePath(ISldWorks app, string customPath)
        {
            return ResolveTemplatePath(app, customPath, false);
        }

        private string ResolveTemplatePath(ISldWorks app, string customPath, bool isAssembly)
        {
            if (!string.IsNullOrWhiteSpace(customPath) && File.Exists(customPath))
            {
                return customPath;
            }

            try
            {
                int prefId = isAssembly
                    ? (int)swUserPreferenceStringValue_e.swDefaultTemplateAssembly
                    : (int)swUserPreferenceStringValue_e.swDefaultTemplatePart;
                string prefTemplate = app.GetUserPreferenceStringValue(prefId);
                if (!string.IsNullOrWhiteSpace(prefTemplate) && File.Exists(prefTemplate))
                {
                    return prefTemplate;
                }
            }
            catch
            {
            }

            string pattern = isAssembly ? "*.asmdot" : "*.prtdot";
            string progDataSw = @"C:\ProgramData\SOLIDWORKS";
            if (Directory.Exists(progDataSw))
            {
                string[] allTemplates = Directory.GetFiles(progDataSw, pattern, SearchOption.AllDirectories);
                foreach (string f in allTemplates)
                {
                    if (f.IndexOf(@"\MBD\", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        return f;
                    }
                }
                if (allTemplates.Length > 0)
                {
                    return allTemplates[0];
                }
            }

            throw new FileNotFoundException(isAssembly
                ? "SolidWorks Montaj sablonu (.asmdot) bulunamadi."
                : "SolidWorks Parca sablonu (.prtdot) bulunamadi.");
        }

        private string ResolveComponentFilePath(string rawPath)
        {
            string p = rawPath.Trim();
            string resolved = p;
            if (!Path.IsPathRooted(p))
            {
                string wsCandidate = Path.GetFullPath(Path.Combine(_workspaceRoot, p));
                string outCandidate = Path.GetFullPath(Path.Combine(_defaultOutputDir, p));
                if (File.Exists(wsCandidate))
                {
                    resolved = wsCandidate;
                }
                else
                {
                    resolved = outCandidate;
                }
            }
            else
            {
                resolved = Path.GetFullPath(p);
            }

            if (!File.Exists(resolved) && string.IsNullOrEmpty(Path.GetExtension(resolved)))
            {
                if (File.Exists(resolved + ".SLDPRT")) resolved += ".SLDPRT";
                else if (File.Exists(resolved + ".SLDASM")) resolved += ".SLDASM";
            }

            if (!File.Exists(resolved))
            {
                throw new FileNotFoundException("Montaja eklenecek bilesen dosyasi bulunamadi: " + resolved);
            }
            return resolved;
        }

        private static IComponent2 FindComponentByName(IAssemblyDoc assyDoc, string name)
        {
            if (assyDoc == null || string.IsNullOrWhiteSpace(name)) return null;
            string req = name.Trim();
            object[] comps = assyDoc.GetComponents(false) as object[];
            if (comps == null) return null;

            foreach (object cObj in comps)
            {
                IComponent2 c = cObj as IComponent2;
                if (c == null) continue;
                if (string.Equals(c.Name2, req, StringComparison.OrdinalIgnoreCase)) return c;
            }

            // Try matching instance prefix like "Rotor" -> "Rotor-1" or "Rotor-1@Asm" -> "Rotor-1"
            int atIdx = req.IndexOf('@');
            string reqShort = atIdx >= 0 ? req.Substring(0, atIdx) : req;
            foreach (object cObj in comps)
            {
                IComponent2 c = cObj as IComponent2;
                if (c == null) continue;
                if (string.Equals(c.Name2, reqShort, StringComparison.OrdinalIgnoreCase)) return c;
            }

            foreach (object cObj in comps)
            {
                IComponent2 c = cObj as IComponent2;
                if (c == null) continue;
                if (c.Name2.StartsWith(reqShort + "-", StringComparison.OrdinalIgnoreCase)) return c;
            }

            return null;
        }

        private static double[] TransformPoint(IMathUtility mathUtil, IMathTransform xform, double[] pt)
        {
            if (pt == null || pt.Length < 3) return new double[] { 0.0, 0.0, 0.0 };
            if (mathUtil == null || xform == null) return new double[] { pt[0], pt[1], pt[2] };
            try
            {
                IMathPoint mp = (IMathPoint)mathUtil.CreatePoint(pt);
                IMathPoint tp = (IMathPoint)mp.MultiplyTransform(xform);
                double[] arr = tp.ArrayData as double[];
                if (arr != null && arr.Length >= 3) return new double[] { arr[0], arr[1], arr[2] };
            }
            catch { }
            return new double[] { pt[0], pt[1], pt[2] };
        }

        private static double[] TransformUnitVector(IMathUtility mathUtil, IMathTransform xform, double[] vec)
        {
            if (vec == null || vec.Length < 3) return new double[] { 0.0, 0.0, 1.0 };
            double[] res = new double[] { vec[0], vec[1], vec[2] };
            if (mathUtil != null && xform != null)
            {
                try
                {
                    IMathVector mv = (IMathVector)mathUtil.CreateVector(vec);
                    IMathVector tv = (IMathVector)mv.MultiplyTransform(xform);
                    double[] arr = tv.ArrayData as double[];
                    if (arr != null && arr.Length >= 3)
                    {
                        res = new double[] { arr[0], arr[1], arr[2] };
                    }
                }
                catch { }
            }
            Normalize3D(res);
            return res;
        }

        private static double NormalizeRadians0To2Pi(double rad)
        {
            const double twoPi = 2.0 * Math.PI;
            double wrapped = rad % twoPi;
            if (wrapped < 0.0) wrapped += twoPi;
            if (Math.Abs(wrapped - twoPi) < 1e-12) wrapped = 0.0;
            return wrapped;
        }

        private static string FormatDynamicComponentAngles(ISldWorks app, IAssemblyDoc assyDoc)
        {
            if (app == null || assyDoc == null) return "";
            try
            {
                IMathUtility mathUtil = (IMathUtility)app.GetMathUtility();
                object[] comps = assyDoc.GetComponents(false) as object[];
                if (comps == null || mathUtil == null) return "";

                var parts = new List<string>();
                foreach (object cObj in comps)
                {
                    IComponent2 comp = cObj as IComponent2;
                    if (comp == null || comp.IsFixed()) continue;
                    IMathTransform xf = comp.Transform2;
                    if (xf == null) continue;
                    double[] yAxis = TransformUnitVector(mathUtil, xf, new double[] { 0.0, 1.0, 0.0 });
                    double[] xAxis = TransformUnitVector(mathUtil, xf, new double[] { 1.0, 0.0, 0.0 });
                    double angleXDeg = Math.Atan2(yAxis[2], yAxis[1]) * 180.0 / Math.PI;
                    double angleZDeg = Math.Atan2(xAxis[1], xAxis[0]) * 180.0 / Math.PI;
                    parts.Add(string.Format(CultureInfo.InvariantCulture, "{0}(ax={1:0.##},az={2:0.##})", comp.Name2, angleXDeg, angleZDeg));
                }
                return string.Join(", ", parts);
            }
            catch
            {
                return "";
            }
        }

        private bool ResolveAndSelectMateEntity(
            ISldWorks app,
            IModelDoc2 doc,
            IAssemblyDoc assyDoc,
            ISelectionMgr selMgr,
            object spec,
            out string resolvedDesc,
            out IComponent2 involvedComp)
        {
            resolvedDesc = Convert.ToString(spec ?? "");
            involvedComp = null;

            string specStr = spec as string;
            if (specStr != null)
            {
                string trimmed = specStr.Trim();
                resolvedDesc = trimmed;
                if (string.IsNullOrEmpty(trimmed)) return false;

                string[] tryTypes = new string[] { "PLANE", "AXIS", "EXTSKETCHPOINT", "FACE", "" };
                foreach (string t in tryTypes)
                {
                    if (doc.Extension.SelectByID2(trimmed, t, 0.0, 0.0, 0.0, true, 1, null, 0))
                    {
                        return true;
                    }
                }

                // Fallback for localized component plane strings like "Front@Rotor-1"
                int firstAt = trimmed.IndexOf('@');
                if (firstAt > 0)
                {
                    string featPart = trimmed.Substring(0, firstAt).Trim();
                    string rest = trimmed.Substring(firstAt + 1).Trim();
                    int secondAt = rest.IndexOf('@');
                    string compName = secondAt >= 0 ? rest.Substring(0, secondAt).Trim() : rest;
                    IComponent2 comp = FindComponentByName(assyDoc, compName);
                    if (comp != null)
                    {
                        involvedComp = comp;
                        string planeRealName;
                        IFeature pFeat = FindComponentRefPlane(comp, featPart, out planeRealName);
                        if (pFeat != null)
                        {
                            string selId = pFeat.Name + "@" + comp.GetSelectByIDString();
                            resolvedDesc = selId;
                            return doc.Extension.SelectByID2(selId, "PLANE", 0.0, 0.0, 0.0, true, 1, null, 0);
                        }
                    }
                }
                return false;
            }

            var dict = spec as Dictionary<string, object>;
            if (dict == null) return false;

            string compField = ReadDictString(dict, "component", "");
            string selectId = ReadDictString(dict, "select_id", "");
            if (!string.IsNullOrEmpty(compField)
                && !string.Equals(compField, "assembly", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(compField, "__assembly__", StringComparison.OrdinalIgnoreCase))
            {
                involvedComp = FindComponentByName(assyDoc, compField);
                if (involvedComp == null)
                {
                    resolvedDesc = "Bilesen bulunamadi: " + compField;
                    return false;
                }
            }

            if (!string.IsNullOrEmpty(selectId))
            {
                resolvedDesc = selectId;
                return doc.Extension.SelectByID2(selectId, "", 0.0, 0.0, 0.0, true, 1, null, 0);
            }

            string planeReq = ReadDictString(dict, "plane", "");
            if (!string.IsNullOrEmpty(planeReq))
            {
                if (involvedComp == null)
                {
                    string asmPlaneName;
                    bool allowFb = IsCanonicalPlaneAlias(planeReq);
                    IFeature asmPlane = FindReferencePlane(doc, planeReq, out asmPlaneName, allowFb);
                    if (asmPlane == null)
                    {
                        resolvedDesc = "Montaj duzlemi bulunamadi: " + planeReq;
                        return false;
                    }
                    resolvedDesc = asmPlaneName + "@Assembly";
                    if (doc.Extension.SelectByID2(asmPlane.Name, "PLANE", 0.0, 0.0, 0.0, true, 1, null, 0))
                    {
                        return true;
                    }
                    SelectData sdPlane = selMgr.CreateSelectData();
                    if (sdPlane != null) sdPlane.Mark = 1;
                    return ((IEntity)asmPlane).Select4(true, sdPlane);
                }

                string compPlaneName;
                IFeature compPlane = FindComponentRefPlane(involvedComp, planeReq, out compPlaneName);
                if (compPlane == null)
                {
                    resolvedDesc = "Bilesen duzlemi bulunamadi: " + planeReq + "@" + involvedComp.Name2;
                    return false;
                }
                string fullPlaneId = compPlane.Name + "@" + involvedComp.GetSelectByIDString();
                resolvedDesc = fullPlaneId;
                if (doc.Extension.SelectByID2(fullPlaneId, "PLANE", 0.0, 0.0, 0.0, true, 1, null, 0))
                {
                    return true;
                }
                string docTitleNoExt = Path.GetFileNameWithoutExtension(doc.GetTitle());
                string altPlaneId = compPlane.Name + "@" + involvedComp.Name2 + "@" + docTitleNoExt;
                return doc.Extension.SelectByID2(altPlaneId, "PLANE", 0.0, 0.0, 0.0, true, 1, null, 0);
            }

            string faceType = ReadDictString(dict, "face_type", "").Trim().ToLowerInvariant();
            bool wantOrigin = ReadDictBool(dict, "origin", false) || faceType == "origin";
            if (wantOrigin)
            {
                if (involvedComp == null)
                {
                    resolvedDesc = "Origin@Assembly";
                    return doc.Extension.SelectByID2("Point1@Origin", "EXTSKETCHPOINT", 0.0, 0.0, 0.0, true, 1, null, 0);
                }
                string originId = "Point1@Origin@" + involvedComp.GetSelectByIDString();
                resolvedDesc = originId;
                if (doc.Extension.SelectByID2(originId, "EXTSKETCHPOINT", 0.0, 0.0, 0.0, true, 1, null, 0))
                {
                    return true;
                }
                IFeature cf = (IFeature)involvedComp.FirstFeature();
                while (cf != null)
                {
                    if (string.Equals(cf.GetTypeName2(), "OriginProfileFeature", StringComparison.OrdinalIgnoreCase))
                    {
                        string altOrigin = "Point1@" + cf.Name + "@" + involvedComp.GetSelectByIDString();
                        resolvedDesc = altOrigin;
                        if (doc.Extension.SelectByID2(altOrigin, "EXTSKETCHPOINT", 0.0, 0.0, 0.0, true, 1, null, 0))
                        {
                            return true;
                        }
                    }
                    cf = (IFeature)cf.GetNextFeature();
                }
                return false;
            }

            if (involvedComp == null)
            {
                resolvedDesc = "Topolojik yuzey secimi icin 'component' belirtilmelidir.";
                return false;
            }

            double? reqDiaMm = ReadDictNullableDouble(dict, "diameter_mm");
            double diaTolMm = ReadDictDouble(dict, "tolerance_mm", 0.5);
            double[] reqNormal = ReadDictVector3(dict, "normal");
            double[] reqAxis = ReadDictVector3(dict, "axis");
            double[] reqPointMm = ReadDictVector3(dict, "point_mm");

            if (string.IsNullOrEmpty(faceType))
            {
                if (reqDiaMm.HasValue || reqAxis != null) faceType = "cylinder";
                else faceType = "planar";
            }

            if (reqNormal != null) Normalize3D(reqNormal);
            if (reqAxis != null) Normalize3D(reqAxis);
            double[] reqPointM = reqPointMm != null
                ? new double[] { MmToMeters(reqPointMm[0]), MmToMeters(reqPointMm[1]), MmToMeters(reqPointMm[2]) }
                : null;

            object bInfo;
            object[] bodies = involvedComp.GetBodies3((int)swBodyType_e.swSolidBody, out bInfo) as object[];
            if (bodies == null)
            {
                bodies = involvedComp.GetBodies2((int)swBodyType_e.swSolidBody) as object[];
            }
            if (bodies == null || bodies.Length == 0)
            {
                resolvedDesc = "Bilesen katisi bulunamadi: " + involvedComp.Name2;
                return false;
            }

            IMathUtility mathUtil = (IMathUtility)app.GetMathUtility();
            IMathTransform compXform = involvedComp.Transform2;

            IFace2 bestFace = null;
            double bestScore = double.MaxValue;
            string bestSummary = "";

            foreach (object bObj in bodies)
            {
                IBody2 body = bObj as IBody2;
                if (body == null) continue;
                IFace2 face = (IFace2)body.GetFirstFace();
                while (face != null)
                {
                    ISurface surf = (ISurface)face.GetSurface();
                    if (surf != null)
                    {
                        double area = face.GetArea();
                        double[] fBox = face.GetBox() as double[];
                        double[] localMid = (fBox != null && fBox.Length >= 6)
                            ? new double[] { 0.5 * (fBox[0] + fBox[3]), 0.5 * (fBox[1] + fBox[4]), 0.5 * (fBox[2] + fBox[5]) }
                            : new double[] { 0.0, 0.0, 0.0 };
                        double[] assyMid = TransformPoint(mathUtil, compXform, localMid);

                        if (faceType == "planar" && surf.IsPlane())
                        {
                            double[] locN = face.Normal as double[];
                            if (locN != null && locN.Length >= 3)
                            {
                                double[] assyN = TransformUnitVector(mathUtil, compXform, locN);
                                bool ok = true;
                                if (reqNormal != null)
                                {
                                    double dotN = assyN[0] * reqNormal[0] + assyN[1] * reqNormal[1] + assyN[2] * reqNormal[2];
                                    if (dotN < 0.90) ok = false;
                                }

                                if (ok)
                                {
                                    double score;
                                    if (reqPointM != null)
                                    {
                                        double[] pParams = surf.PlaneParams as double[];
                                        double[] assyRoot = (pParams != null && pParams.Length >= 6)
                                            ? TransformPoint(mathUtil, compXform, new double[] { pParams[3], pParams[4], pParams[5] })
                                            : assyMid;
                                        double planeDist = Math.Abs(
                                            (reqPointM[0] - assyRoot[0]) * assyN[0] +
                                            (reqPointM[1] - assyRoot[1]) * assyN[1] +
                                            (reqPointM[2] - assyRoot[2]) * assyN[2]);
                                        double midDist = Math.Sqrt(
                                            Math.Pow(reqPointM[0] - assyMid[0], 2) +
                                            Math.Pow(reqPointM[1] - assyMid[1], 2) +
                                            Math.Pow(reqPointM[2] - assyMid[2], 2));
                                        score = planeDist + 0.05 * midDist;
                                    }
                                    else
                                    {
                                        score = -area;
                                    }

                                    if (score < bestScore)
                                    {
                                        bestScore = score;
                                        bestFace = face;
                                        bestSummary = string.Format(CultureInfo.InvariantCulture,
                                            "PlanarFace@{0}(n=[{1:F2},{2:F2},{3:F2}])",
                                            involvedComp.Name2, assyN[0], assyN[1], assyN[2]);
                                    }
                                }
                            }
                        }
                        else if (faceType == "cylinder" && surf.IsCylinder())
                        {
                            double[] cParams = surf.CylinderParams as double[];
                            if (cParams != null && cParams.Length >= 7)
                            {
                                double diaMm = cParams[6] * 2000.0;
                                double[] assyOrig = TransformPoint(mathUtil, compXform, new double[] { cParams[0], cParams[1], cParams[2] });
                                double[] assyAxis = TransformUnitVector(mathUtil, compXform, new double[] { cParams[3], cParams[4], cParams[5] });

                                bool ok = true;
                                if (reqDiaMm.HasValue && Math.Abs(diaMm - reqDiaMm.Value) > diaTolMm) ok = false;
                                if (reqAxis != null)
                                {
                                    double dotA = Math.Abs(assyAxis[0] * reqAxis[0] + assyAxis[1] * reqAxis[1] + assyAxis[2] * reqAxis[2]);
                                    if (dotA < 0.90) ok = false;
                                }

                                if (ok)
                                {
                                    double score;
                                    if (reqPointM != null)
                                    {
                                        double dx = reqPointM[0] - assyOrig[0];
                                        double dy = reqPointM[1] - assyOrig[1];
                                        double dz = reqPointM[2] - assyOrig[2];
                                        double proj = dx * assyAxis[0] + dy * assyAxis[1] + dz * assyAxis[2];
                                        double px = dx - proj * assyAxis[0];
                                        double py = dy - proj * assyAxis[1];
                                        double pz = dz - proj * assyAxis[2];
                                        double axisDist = Math.Sqrt(px * px + py * py + pz * pz);
                                        double midDist = Math.Sqrt(
                                            Math.Pow(reqPointM[0] - assyMid[0], 2) +
                                            Math.Pow(reqPointM[1] - assyMid[1], 2) +
                                            Math.Pow(reqPointM[2] - assyMid[2], 2));
                                        score = axisDist + 0.05 * midDist;
                                    }
                                    else
                                    {
                                        score = -area;
                                    }

                                    if (score < bestScore)
                                    {
                                        bestScore = score;
                                        bestFace = face;
                                        bestSummary = string.Format(CultureInfo.InvariantCulture,
                                            "CylinderFace@{0}(D={1:F2}mm)",
                                            involvedComp.Name2, diaMm);
                                    }
                                }
                            }
                        }
                    }
                    face = (IFace2)face.GetNextFace();
                }
            }

            if (bestFace == null)
            {
                resolvedDesc = string.Format("Kriterlere uyan {0} yuzeyi bulunamadi ({1})", faceType, involvedComp.Name2);
                return false;
            }

            IEntity ent = bestFace as IEntity;
            if (ent == null) return false;

            SelectData sd = selMgr.CreateSelectData();
            if (sd != null) sd.Mark = 1;
            int countBefore = selMgr.GetSelectedObjectCount2(-1);
            bool selected = ent.Select4(true, sd);
            int countAfter = selMgr.GetSelectedObjectCount2(-1);
            resolvedDesc = bestSummary;
            return selected && countAfter > countBefore;
        }

        private IModelDoc2 ActivateDocumentIfSpecified(ISldWorks app, string documentPath, int? preferredDocType)
        {
            if (string.IsNullOrWhiteSpace(documentPath))
            {
                return app.ActiveDoc as IModelDoc2;
            }

            string fullPath = ResolveComponentFilePath(documentPath);
            int docType;
            if (fullPath.EndsWith(".sldasm", StringComparison.OrdinalIgnoreCase))
            {
                docType = (int)swDocumentTypes_e.swDocASSEMBLY;
            }
            else if (fullPath.EndsWith(".slddrw", StringComparison.OrdinalIgnoreCase))
            {
                docType = (int)swDocumentTypes_e.swDocDRAWING;
            }
            else if (fullPath.EndsWith(".sldprt", StringComparison.OrdinalIgnoreCase))
            {
                docType = (int)swDocumentTypes_e.swDocPART;
            }
            else
            {
                docType = preferredDocType.HasValue ? preferredDocType.Value : (int)swDocumentTypes_e.swDocPART;
            }

            IModelDoc2 targetDoc = null;
            try { targetDoc = app.GetOpenDocumentByName(fullPath) as IModelDoc2; } catch { }

            if (targetDoc == null)
            {
                try
                {
                    object[] openDocs = app.GetDocuments() as object[];
                    if (openDocs != null)
                    {
                        foreach (object dObj in openDocs)
                        {
                            IModelDoc2 candidate = dObj as IModelDoc2;
                            if (candidate == null) continue;
                            string pName = "";
                            try { pName = candidate.GetPathName() ?? ""; } catch { }
                            if (!string.IsNullOrEmpty(pName) && string.Equals(Path.GetFullPath(pName), fullPath, StringComparison.OrdinalIgnoreCase))
                            {
                                targetDoc = candidate;
                                break;
                            }
                        }
                    }
                }
                catch { }
            }

            if (targetDoc == null)
            {
                int openErr = 0;
                int openWarn = 0;
                targetDoc = app.OpenDoc6(
                    fullPath,
                    docType,
                    (int)swOpenDocOptions_e.swOpenDocOptions_Silent,
                    "",
                    ref openErr,
                    ref openWarn);
            }

            if (targetDoc == null)
            {
                throw new InvalidOperationException("Belge acilamadi: " + fullPath);
            }

            int actErr = 0;
            app.ActivateDoc3(targetDoc.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref actErr);
            IModelDoc2 activeAfter = app.ActiveDoc as IModelDoc2;
            return activeAfter != null ? activeAfter : targetDoc;
        }

        private void EnsureAssemblyDocument(ISldWorks app, string assemblyPath, out IModelDoc2 doc, out IAssemblyDoc assyDoc)
        {
            doc = ActivateDocumentIfSpecified(app, assemblyPath, (int)swDocumentTypes_e.swDocASSEMBLY);
            if (doc == null || doc.GetType() != (int)swDocumentTypes_e.swDocASSEMBLY)
            {
                throw new InvalidOperationException("Aktif belge bir Montaj (Assembly) belgesi degil.");
            }
            assyDoc = doc as IAssemblyDoc;
            if (assyDoc == null)
            {
                throw new InvalidOperationException("Montaj arayuzu (IAssemblyDoc) alinamadi.");
            }
        }

        private static IFeature CreateGearMateFallback(
            IModelDoc2 doc,
            IAssemblyDoc assyDoc,
            object selObj1,
            object selObj2,
            double ratioNum,
            double ratioDen,
            bool reverse,
            out int errStatus)
        {
            errStatus = (int)swAddMateError_e.swAddMateError_IncorrectMateType;
            try
            {
                IGearMateFeatureData gearData = assyDoc.CreateMateData((int)swMateType_e.swMateGEAR) as IGearMateFeatureData;
                if (gearData == null) return null;

                if (selObj1 != null && selObj2 != null)
                {
                    gearData.EntitiesToMate = new object[] { selObj1, selObj2 };
                }
                gearData.GearRatioNumerator = ratioNum;
                gearData.GearRatioDenominator = ratioDen;
                gearData.Reverse = reverse;

                object createdObj = assyDoc.CreateMate(gearData);
                IFeature feat = createdObj as IFeature;
                if (feat == null && createdObj is IMate2)
                {
                    feat = createdObj as IFeature;
                }
                if (feat != null)
                {
                    IMateFeatureData mfd = gearData as IMateFeatureData;
                    errStatus = mfd != null ? mfd.ErrorStatus : (int)swAddMateError_e.swAddMateError_NoError;
                }
                return feat;
            }
            catch (Exception ex)
            {
                Logger.Warn("CreateGearMateFallback failed: " + ex.Message);
                return null;
            }
        }

        private static void DeleteMateByName(IModelDoc2 doc, IAssemblyDoc assyDoc, string mateName)
        {
            if (doc == null || string.IsNullOrWhiteSpace(mateName)) return;
            try
            {
                IFeature feat = (IFeature)doc.FirstFeature();
                while (feat != null)
                {
                    if (string.Equals(feat.Name, mateName, StringComparison.OrdinalIgnoreCase))
                    {
                        doc.ClearSelection2(true);
                        if (feat.Select2(false, 0))
                        {
                            doc.Extension.DeleteSelection2((int)swDeleteSelectionOptions_e.swDelete_Absorbed);
                        }
                        doc.ClearSelection2(true);
                        return;
                    }
                    if (string.Equals(feat.GetTypeName2(), "MateGroup", StringComparison.OrdinalIgnoreCase))
                    {
                        IFeature sub = (IFeature)feat.GetFirstSubFeature();
                        while (sub != null)
                        {
                            if (string.Equals(sub.Name, mateName, StringComparison.OrdinalIgnoreCase))
                            {
                                doc.ClearSelection2(true);
                                if (sub.Select2(false, 0))
                                {
                                    doc.Extension.DeleteSelection2((int)swDeleteSelectionOptions_e.swDelete_Absorbed);
                                }
                                doc.ClearSelection2(true);
                                return;
                            }
                            sub = (IFeature)sub.GetNextSubFeature();
                        }
                    }
                    feat = (IFeature)feat.GetNextFeature();
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("DeleteMateByName failed for '" + mateName + "': " + ex.Message);
            }
        }

        private static List<Dictionary<string, object>> ReadAssemblyMates(IModelDoc2 doc)
        {
            var mates = new List<Dictionary<string, object>>();
            if (doc == null) return mates;
            try
            {
                IFeature feat = (IFeature)doc.FirstFeature();
                while (feat != null)
                {
                    if (string.Equals(feat.GetTypeName2(), "MateGroup", StringComparison.OrdinalIgnoreCase))
                    {
                        IFeature sub = (IFeature)feat.GetFirstSubFeature();
                        while (sub != null)
                        {
                            bool isWarn = false;
                            int errCode = 0;
                            try { errCode = sub.GetErrorCode2(out isWarn); } catch { }
                            bool suppressed = false;
                            try { suppressed = sub.IsSuppressed(); } catch { }

                            var mDict = new Dictionary<string, object>();
                            mDict["name"] = sub.Name;
                            mDict["type"] = sub.GetTypeName2();
                            mDict["suppressed"] = suppressed;
                            mDict["status"] = errCode == 0 ? "Basarili" : "Sorunlu";
                            if (errCode != 0) mDict["error_code"] = errCode;

                            IGearMateFeatureData gd = sub.GetDefinition() as IGearMateFeatureData;
                            if (gd != null)
                            {
                                mDict["ratio_num"] = gd.GearRatioNumerator;
                                mDict["ratio_den"] = gd.GearRatioDenominator;
                                mDict["gear_reverse"] = gd.Reverse;
                            }
                            mates.Add(mDict);
                            sub = (IFeature)sub.GetNextSubFeature();
                        }
                    }
                    feat = (IFeature)feat.GetNextFeature();
                }
            }
            catch { }
            return mates;
        }

        private static List<Dictionary<string, object>> ReadAssemblyComponentPoses(ISldWorks app, IAssemblyDoc assyDoc)
        {
            var poses = new List<Dictionary<string, object>>();
            if (app == null || assyDoc == null) return poses;
            try
            {
                IMathUtility mathUtil = (IMathUtility)app.GetMathUtility();
                object[] comps = assyDoc.GetComponents(false) as object[];
                if (comps == null) return poses;

                foreach (object cObj in comps)
                {
                    IComponent2 comp = cObj as IComponent2;
                    if (comp == null) continue;

                    var pDict = new Dictionary<string, object>();
                    pDict["component_name"] = comp.Name2;
                    pDict["is_fixed"] = comp.IsFixed();

                    IMathTransform xf = comp.Transform2;
                    if (xf != null && mathUtil != null)
                    {
                        double[] originMm = TransformPoint(mathUtil, xf, new double[] { 0.0, 0.0, 0.0 });
                        double[] xAxis = TransformUnitVector(mathUtil, xf, new double[] { 1.0, 0.0, 0.0 });
                        double angleZDeg = Math.Round(Math.Atan2(xAxis[1], xAxis[0]) * 180.0 / Math.PI, 4);
                        pDict["origin_mm"] = new double[]
                        {
                            MetersToMm(originMm[0]),
                            MetersToMm(originMm[1]),
                            MetersToMm(originMm[2])
                        };
                        pDict["angle_z_deg"] = angleZDeg;
                    }
                    poses.Add(pDict);
                }
            }
            catch { }
            return poses;
        }

        private static Dictionary<string, object> ReadComponentBoxMm(IComponent2 comp)
        {
            var boxDict = new Dictionary<string, object>();
            if (comp == null) return boxDict;
            try
            {
                double[] box = comp.GetBox(false, false) as double[];
                if (box != null && box.Length >= 6)
                {
                    double minX = MetersToMm(box[0]);
                    double minY = MetersToMm(box[1]);
                    double minZ = MetersToMm(box[2]);
                    double maxX = MetersToMm(box[3]);
                    double maxY = MetersToMm(box[4]);
                    double maxZ = MetersToMm(box[5]);
                    boxDict["min_mm"] = new double[] { minX, minY, minZ };
                    boxDict["max_mm"] = new double[] { maxX, maxY, maxZ };
                    boxDict["center_mm"] = new double[]
                    {
                        Math.Round(0.5 * (minX + maxX), 3),
                        Math.Round(0.5 * (minY + maxY), 3),
                        Math.Round(0.5 * (minZ + maxZ), 3)
                    };
                    boxDict["size_x_mm"] = Math.Round(maxX - minX, 3);
                    boxDict["size_y_mm"] = Math.Round(maxY - minY, 3);
                    boxDict["size_z_mm"] = Math.Round(maxZ - minZ, 3);
                }
            }
            catch { }
            return boxDict;
        }

        private static bool IsComponentBoxValid(Dictionary<string, object> boxDict)
        {
            if (boxDict == null || !boxDict.ContainsKey("size_x_mm")) return false;
            double sx = Convert.ToDouble(boxDict["size_x_mm"]);
            double sy = Convert.ToDouble(boxDict["size_y_mm"]);
            double sz = Convert.ToDouble(boxDict["size_z_mm"]);
            return !double.IsNaN(sx) && !double.IsNaN(sy) && !double.IsNaN(sz)
                && !double.IsInfinity(sx) && !double.IsInfinity(sy) && !double.IsInfinity(sz)
                && sx > 0.0 && sy > 0.0 && sz > 0.0;
        }

        private static IDimension ReadMateDimension(IModelDoc2 doc, string mateName)
        {
            if (doc == null || string.IsNullOrWhiteSpace(mateName)) return null;

            string[] paramCandidates = new string[]
            {
                "D1@" + mateName,
                "D1@" + mateName + "@" + Path.GetFileNameWithoutExtension(doc.GetTitle()),
                "D1@" + mateName + "@" + doc.GetTitle()
            };
            foreach (string pName in paramCandidates)
            {
                try
                {
                    IDimension pDim = doc.Parameter(pName) as IDimension;
                    if (pDim != null) return pDim;
                }
                catch { }
            }

            IFeature feat = (IFeature)doc.FirstFeature();
            while (feat != null)
            {
                if (string.Equals(feat.Name, mateName, StringComparison.OrdinalIgnoreCase))
                {
                    IDisplayDimension dd = (IDisplayDimension)feat.GetFirstDisplayDimension();
                    if (dd != null)
                    {
                        IDimension d = (IDimension)dd.GetDimension2(0);
                        if (d != null) return d;
                    }
                }

                if (string.Equals(feat.GetTypeName2(), "MateGroup", StringComparison.OrdinalIgnoreCase))
                {
                    IFeature sub = (IFeature)feat.GetFirstSubFeature();
                    while (sub != null)
                    {
                        if (string.Equals(sub.Name, mateName, StringComparison.OrdinalIgnoreCase))
                        {
                            IDisplayDimension ddSub = (IDisplayDimension)sub.GetFirstDisplayDimension();
                            if (ddSub != null)
                            {
                                IDimension dSub = (IDimension)ddSub.GetDimension2(0);
                                if (dSub != null) return dSub;
                            }
                        }
                        sub = (IFeature)sub.GetNextSubFeature();
                    }
                }
                feat = (IFeature)feat.GetNextFeature();
            }

            return null;
        }

        private List<Dictionary<string, object>> RunSingleInterferenceCheck(
            IModelDoc2 doc,
            IAssemblyDoc assyDoc,
            bool treatCoincidenceAsInterference,
            bool ignoreHiddenBodies,
            out double totalOverlapVolMm3)
        {
            totalOverlapVolMm3 = 0.0;
            var pairs = new List<Dictionary<string, object>>();

            IInterferenceDetectionMgr mgr = null;
            try
            {
                mgr = assyDoc.InterferenceDetectionManager;
                if (mgr != null)
                {
                    mgr.TreatCoincidenceAsInterference = treatCoincidenceAsInterference;
                    mgr.TreatSubAssembliesAsComponents = true;
                    mgr.IncludeMultibodyPartInterferences = true;
                    mgr.IgnoreHiddenBodies = ignoreHiddenBodies;
                    mgr.MakeInterferingPartsTransparent = false;
                    mgr.CreateFastenersFolder = false;

                    object[] interfs = mgr.GetInterferences() as object[];
                    if (interfs != null)
                    {
                        foreach (object item in interfs)
                        {
                            IInterference intr = item as IInterference;
                            if (intr == null) continue;

                            double volMm3 = Math.Round(intr.Volume * 1e9, 4);
                            var compNames = new List<string>();
                            object[] comps = intr.Components as object[];
                            if (comps != null)
                            {
                                foreach (object cObj in comps)
                                {
                                    IComponent2 c = cObj as IComponent2;
                                    if (c != null) compNames.Add(c.Name2);
                                }
                            }

                            var pEntry = new Dictionary<string, object>();
                            pEntry["part_a"] = compNames.Count > 0 ? compNames[0] : "UnknownA";
                            pEntry["part_b"] = compNames.Count > 1 ? compNames[1] : "UnknownB";
                            pEntry["volume_mm3"] = volMm3;
                            pairs.Add(pEntry);
                            totalOverlapVolMm3 += volMm3;
                        }
                    }
                    return pairs;
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("InterferenceDetectionManager fallback to ToolsCheckInterference2: " + ex.Message);
                pairs.Clear();
                totalOverlapVolMm3 = 0.0;
            }
            finally
            {
                if (mgr != null)
                {
                    try { mgr.Done(); } catch { }
                }
            }

            // Fallback via IAssemblyDoc.ToolsCheckInterference2
            object[] allComps = assyDoc.GetComponents(true) as object[];
            if (allComps != null && allComps.Length > 1)
            {
                var checkList = new List<IComponent2>();
                foreach (object cObj in allComps)
                {
                    IComponent2 c = cObj as IComponent2;
                    if (c == null) continue;
                    if (ignoreHiddenBodies && c.Visible == (int)swComponentVisibilityState_e.swComponentHidden) continue;
                    checkList.Add(c);
                }

                if (checkList.Count > 1)
                {
                    object c1Obj = null;
                    object c2Obj = null;
                    assyDoc.ToolsCheckInterference2(
                        checkList.Count,
                        checkList.ToArray(),
                        treatCoincidenceAsInterference,
                        out c1Obj,
                        out c2Obj);

                    object[] c1Arr = c1Obj as object[];
                    object[] c2Arr = c2Obj as object[];
                    if (c1Arr != null && c2Arr != null)
                    {
                        int pairCount = Math.Min(c1Arr.Length, c2Arr.Length);
                        for (int i = 0; i < pairCount; i++)
                        {
                            IComponent2 ca = c1Arr[i] as IComponent2;
                            IComponent2 cb = c2Arr[i] as IComponent2;
                            var pEntry = new Dictionary<string, object>();
                            pEntry["part_a"] = ca != null ? ca.Name2 : "UnknownA";
                            pEntry["part_b"] = cb != null ? cb.Name2 : "UnknownB";
                            pEntry["volume_mm3"] = 0.0;
                            pairs.Add(pEntry);
                        }
                    }
                }
            }

            return pairs;
        }

        private static string GetMateErrorName(int status, bool mateReturned)
        {
            if (!mateReturned && status == 0) return "MateObjectNull";
            switch (status)
            {
                case (int)swAddMateError_e.swAddMateError_NoError:
                    return "NoError";
                case (int)swAddMateError_e.swAddMateError_IncorrectMateType:
                    return "IncorrectMateType";
                case (int)swAddMateError_e.swAddMateError_IncorrectAlignment:
                    return "IncorrectAlignment";
                case (int)swAddMateError_e.swAddMateError_IncorrectSelections:
                    return "IncorrectSelections";
                case (int)swAddMateError_e.swAddMateError_OverDefinedAssembly:
                    return "OverDefinedAssembly";
                case (int)swAddMateError_e.swAddMateError_IncorrectGearRatios:
                    return "IncorrectGearRatios";
                default:
                    return "ErrorStatus(" + status + ")";
            }
        }

        private static string ReadDictString(Dictionary<string, object> dict, string key, string defaultVal)
        {
            if (dict != null && dict.ContainsKey(key) && dict[key] != null)
            {
                return Convert.ToString(dict[key]);
            }
            return defaultVal;
        }

        private static bool ReadDictBool(Dictionary<string, object> dict, string key, bool defaultVal)
        {
            if (dict != null && dict.ContainsKey(key) && dict[key] != null)
            {
                if (dict[key] is bool) return (bool)dict[key];
                bool parsed;
                if (bool.TryParse(Convert.ToString(dict[key]), out parsed)) return parsed;
            }
            return defaultVal;
        }

        private static double ReadDictDouble(Dictionary<string, object> dict, string key, double defaultVal)
        {
            if (dict != null && dict.ContainsKey(key) && dict[key] != null)
            {
                return Convert.ToDouble(dict[key], CultureInfo.InvariantCulture);
            }
            return defaultVal;
        }

        private static double? ReadDictNullableDouble(Dictionary<string, object> dict, string key)
        {
            if (dict != null && dict.ContainsKey(key) && dict[key] != null)
            {
                return Convert.ToDouble(dict[key], CultureInfo.InvariantCulture);
            }
            return null;
        }

        private static double[] ReadDictVector3(Dictionary<string, object> dict, string key)
        {
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null) return null;
            object raw = dict[key];
            System.Collections.IEnumerable seq = raw as System.Collections.IEnumerable;
            if (seq == null || raw is string) return null;

            var vals = new List<double>();
            foreach (object item in seq)
            {
                vals.Add(Convert.ToDouble(item, CultureInfo.InvariantCulture));
            }
            if (vals.Count < 3) return null;
            return new double[] { vals[0], vals[1], vals[2] };
        }

        private static string GetDocTypeName(int docType)
        {
            switch (docType)
            {
                case (int)swDocumentTypes_e.swDocPART:
                    return "Part";
                case (int)swDocumentTypes_e.swDocASSEMBLY:
                    return "Assembly";
                case (int)swDocumentTypes_e.swDocDRAWING:
                    return "Drawing";
                default:
                    return "None/Unknown (" + docType + ")";
            }
        }

        private static string GetConstrainedStatusName(int status)
        {
            switch (status)
            {
                case (int)swConstrainedStatus_e.swFullyConstrained:
                    return "FullyConstrained";
                case (int)swConstrainedStatus_e.swUnderConstrained:
                    return "UnderConstrained";
                case (int)swConstrainedStatus_e.swOverConstrained:
                    return "OverConstrained";
                case (int)swConstrainedStatus_e.swNoSolution:
                    return "NoSolution";
                case (int)swConstrainedStatus_e.swInvalidSolution:
                    return "InvalidSolution";
                case (int)swConstrainedStatus_e.swAutosolveOff:
                    return "AutosolveOff";
                default:
                    return "Unknown (" + status + ")";
            }
        }
    }
}
