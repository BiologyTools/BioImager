using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Diagnostics;
using System.IO;
using CSScripting;
using AForge;
using Color = AForge.Color;
using Rectangle = AForge.Rectangle;
using PointF = AForge.PointF;
using RectangleD = AForge.RectangleD;
using BioLib;
namespace BioImager
{
    public class ImageJ
    {
        public static class Macro
        {
            public class Command
            {
                public string Name { get; set; }
                public string Arguments { get; set; }
                public string Description { get; set; }
                public Command(string name, string args, string description)
                {
                    Name = name;
                    Arguments = args;
                    Description = description;
                }
                public override string ToString()
                {
                    return Name.ToString();
                }
            }
            public class Function
            {
                public string Name { get; set; }
                public string Arguments { get; set; }
                public string Description { get; set; }
                public Function(string name, string args, string description)
                {
                    Name = name;
                    Arguments = args;
                    Description = description;
                }
                public override string ToString()
                {
                    return Name.ToString();
                }
            }
            public static Dictionary<string, Command> Commands = new Dictionary<string, Command>();
            public static Dictionary<string, List<Function>> Functions = new Dictionary<string, List<Function>>();
            internal static void Initialize()
            {
                // A failed initialization may leave a partially populated table.
                // Rebuild it on retry instead of adding the same keys again.
                Commands.Clear();
                Functions.Clear();
                string[] sts = File.ReadAllLines(Path.GetDirectoryName(Environment.ProcessPath) + "/macro-functions.txt");
                foreach (string s in sts)
                {
                    string com = "";
                    string args = "";
                    string doc = "";
                    bool indoc = false, inargs = false;
                    if (!s.StartsWith('#'))
                    {
                        for (int i = 0; i < s.Length; i++)
                        {
                            if (!inargs)
                            {
                                if (s[i] != '(')
                                    com += s[i];
                                else
                                    inargs = true;
                                if (s[i] == ' ')
                                {
                                    inargs = true;
                                    indoc = true;
                                }
                            }
                            else
                            if (!indoc)
                                if (s[i] != ')')
                                    args += s[i];
                                else
                                    indoc = true;
                            else
                                doc += s[i];
                        }
                        if (!Functions.ContainsKey(com))
                            Functions.Add(com, new List<Function>() { new Function(com, args, doc) });
                        else
                            Functions[com].Add(new Function(com, args, doc));
                    }
                }
                string[] cs = File.ReadAllLines(Path.GetDirectoryName(Environment.ProcessPath) + "/macro-commands.csv");
                foreach (string s in cs)
                {
                    int separator = s.IndexOf(',');
                    if (separator <= 0)
                        continue;
                    string name = s[..separator].Trim();
                    if (name.Length == 0 || name == "Command")
                        continue;
                    Commands.TryAdd(name, new Command(name, s[(separator + 1)..], ""));
                }
            }
        }
        public static List<Macro.Command> Macros = new List<Macro.Command>();
        public static List<Process> processes = new List<Process>();
        public static string ImageJPath = Properties.Settings.Default.ImageJPath;
        private static Random rng = new Random();
        static bool init = false;
        public static bool Initialized { get { return init; } private set { } }
        /// It runs a macro in ImageJ
        /// 
        /// @param file the path to the macro file
        /// @param param 
        /// 
        /// @return The macro is being returned.
        public static void RunMacro(string file, string param)
        {
            if (!Initialized && !Initialize())
                return;
            file.Replace("/", "\\");
            Process pr = new Process();
            pr.StartInfo.FileName = ImageJPath;
            pr.StartInfo.Arguments = "-macro " + file + " " + param;

            pr.Start();
            processes.Add(pr);
            Recorder.AddLine("ImageJ.RunMacro(" + file + "," + '"' + param + '"' + ");");
        }
        /// It runs a macro in ImageJ
        /// 
        /// @param con The macro code
        /// @param param The parameters to pass to the macro.
        /// @param headless whether or not to run ImageJ in headless mode
        /// 
        /// @return The macro is returning a string.
        public static void RunString(string con, string param, bool headless)
        {
            if (!Initialized && !Initialize())
                return;
            Process pr = new Process();
            pr.StartInfo.FileName = ImageJPath;
            pr.StartInfo.CreateNoWindow = true;
            string te = rng.Next(0, 9999999).ToString();
            string p = Environment.CurrentDirectory + "\\" + te + ".txt";
            p.Replace("/", "\\");
            File.WriteAllText(p,con);
            if(headless)
                pr.StartInfo.Arguments = "--headless -macro " + p + " " + param;
            else
                pr.StartInfo.Arguments = "-macro " + p + " " + param;
            pr.Start();
            File.Delete(Path.GetDirectoryName(ImageJPath) + "/done.txt");
            processes.Add(pr);
            do
            {
                if (File.Exists(Path.GetDirectoryName(ImageJPath) + "/done.txt"))
                {
                    do
                    {
                        try
                        {
                            File.Delete(Path.GetDirectoryName(ImageJPath) + "/done.txt");
                        }
                        catch (Exception)
                        {
                        
                        }
                    } while (File.Exists(Path.GetDirectoryName(ImageJPath) + "/done.txt"));
                    pr.Kill();
                    break;
                }
            } while (!pr.HasExited);
            File.Delete(p);
        }
        /// It runs a macro on the selected image, saves the result as a new image, and then opens the
        /// new image in a new tab
        /// 
        /// @param con The ImageJ macro to run.
        /// @param headless Whether to run ImageJ in headless mode.
        /// @param onTab Whether to run the macro on current tab of images.
        /// @param bioformats If the image is a bioformats image, it will use the bioformats importer to
        /// open the image.
        /// @param newTab Whether or not the result should open in a new tab.
        /// 
        /// @return The return value is the result of the last statement in the script.
        public static async void RunOnImage(string con, bool headless, bool onTab, bool bioformats, bool newTab)
        {
            if (!Initialized && !Initialize())
                return;
            string filename = "";
            string dir = Path.GetDirectoryName(ImageView.SelectedImage.file);

            if (ImageView.SelectedImage.ID.EndsWith(".ome.tif"))
            {
                filename = Path.GetFileNameWithoutExtension(ImageView.SelectedImage.ID);
                filename = filename.Remove(filename.Length - 4, 4);
            }
            else
                filename = Path.GetFileNameWithoutExtension(ImageView.SelectedImage.ID);
            string file = dir + "\\" + filename + "-temp" + ".ome.tif";
            file = file.Replace("\\", "/");
            string st =
            "run(\"Bio-Formats Importer\", \"open=\" + getArgument + \" autoscale color_mode=Default open_all_series display_rois rois_import=[ROI manager] view=Hyperstack stack_order=XYCZT\"); " + con +
            "run(\"Bio-Formats Exporter\", \"save=" + file + " export compression=Uncompressed\"); " +
            "dir = getDir(\"startup\"); " +
            "File.saveString(\"done\", dir + \"/done.txt\");";
            if(bioformats)
                st =
                "open(getArgument); " + con +
                "run(\"Bio-Formats Exporter\", \"save=" + file + " export compression=Uncompressed\"); " +
                "dir = getDir(\"startup\"); " +
                "File.saveString(\"done\", dir + \"/done.txt\");";
            //We save the image as a temp image as otherwise imagej won't export due to file access error.
            RunString(st, ImageView.SelectedImage.file, headless);

            if (!File.Exists(file))
                return;

            string ffile = dir + "/" + filename + ".ome.tif";
            File.Delete(ffile);
            File.Copy(file, ffile);
            File.Delete(file);
            if (ImageView.SelectedImage.Filename != filename + ".ome.tif" || ImageView.SelectedImage.Filename != filename + ".tif")
            {
                if (ImageView.SelectedImage.filename.EndsWith(".tif"))
                    BioImage.OpenFile(ffile, newTab);
                else
                    BioImage.OpenFile(ffile, true);
            }
            else
            {
                App.viewer.Images[App.viewer.SelectedIndex] = await BioImage.OpenFile(ffile);
            }
            App.viewer.UpdateImage();
            App.viewer.UpdateView();
            Recorder.AddLine("RunOnImage(\"" + con + "\"," + headless + "," + onTab + "," + newTab + ");");
        }

        /// This function is used to initialize the path of the ImageJ.exe file
        /// 
        /// @param path The path to the ImageJ executable.
        public static bool Initialize()
        {
            if (init)
                return true;
            if (!SetImageJPath())
                return false;
            Macro.Initialize();
            Macros.Clear();
            string macroDirectory = Path.Combine(Path.GetDirectoryName(ImageJPath)!, "macros");
            if (Directory.Exists(macroDirectory))
            {
                foreach (string s in Directory.GetFiles(macroDirectory))
                {
                    if (s.EndsWith(".ijm") || s.EndsWith(".txt"))
                        Macros.Add(new Macro.Command(Path.GetFileName(s), "", ""));
                }
            }
            init = true;
            return true;
        }
        /// If the ImageJ path is not set, prompt the user to set it
        /// 
        /// @return The return value is a boolean.
        public static bool SetImageJPath()
        {
            if (Properties.Settings.Default.ImageJPath == "")
            {
                MessageBox.Show("ImageJ path not set. Set the ImageJ executable location.");
                OpenFileDialog file = new OpenFileDialog();
                file.Title = "Set the ImageJ executable location.";
                if (file.ShowDialog() != DialogResult.OK)
                    return false;
                Properties.Settings.Default.ImageJPath = file.FileName;
                Properties.Settings.Default.Save();
                ImageJPath = file.FileName;
                file.Dispose();
                return true;
            }
            else
            {
                ImageJPath = Properties.Settings.Default.ImageJPath;
                return true;
            }
        }

        /* It reads a binary file and returns a ROI object */
        public class RoiDecoder
        {
            #region Params
            // offsets
            public static int VERSION_OFFSET = 4;
            public static int TYPE = 6;
            public static int TOP = 8;
            public static int LEFT = 10;
            public static int BOTTOM = 12;
            public static int RIGHT = 14;
            public static int N_COORDINATES = 16;
            public static int X1 = 18;
            public static int Y1 = 22;
            public static int X2 = 26;
            public static int Y2 = 30;
            public static int XD = 18;
            public static int YD = 22;
            public static int WIDTHD = 26;
            public static int HEIGHTD = 30;
            public static int SIZE = 18;
            public static int STROKE_WIDTH = 34;
            public static int SHAPE_ROI_SIZE = 36;
            public static int STROKE_COLOR = 40;
            public static int FILL_COLOR = 44;
            public static int SUBTYPE = 48;
            public static int OPTIONS = 50;
            public static int ARROW_STYLE = 52;
            public static int FLOAT_PARAM = 52; //ellipse ratio or rotated rect width
            public static int POINT_TYPE = 52;
            public static int ARROW_HEAD_SIZE = 53;
            public static int ROUNDED_RECT_ARC_SIZE = 54;
            public static int POSITION = 56;
            public static int HEADER2_OFFSET = 60;
            public static int COORDINATES = 64;
            // header2 offsets
            public static int C_POSITION = 4;
            public static int Z_POSITION = 8;
            public static int T_POSITION = 12;
            public static int NAME_OFFSET = 16;
            public static int NAME_LENGTH = 20;
            public static int OVERLAY_LABEL_COLOR = 24;
            public static int OVERLAY_FONT_SIZE = 28; //short
            public static int GROUP = 30;  //byte
            public static int IMAGE_OPACITY = 31;  //byte
            public static int IMAGE_SIZE = 32;  //int
            public static int FLOAT_STROKE_WIDTH = 36;  //float
            public static int ROI_PROPS_OFFSET = 40;
            public static int ROI_PROPS_LENGTH = 44;
            public static int COUNTERS_OFFSET = 48;

            // subtypes
            public static int TEXT = 1;
            public static int ARROW = 2;
            public static int ELLIPSE = 3;
            public static int IMAGE = 4;
            public static int ROTATED_RECT = 5;

            // options
            public static int SPLINE_FIT = 1;
            public static int DOUBLE_HEADED = 2;
            public static int OUTLINE = 4;
            public static int OVERLAY_LABELS = 8;
            public static int OVERLAY_NAMES = 16;
            public static int OVERLAY_BACKGROUNDS = 32;
            public static int OVERLAY_BOLD = 64;
            public static int SUB_PIXEL_RESOLUTION = 128;
            public static int DRAW_OFFSET = 256;
            public static int ZERO_TRANSPARENT = 512;
            public static int SHOW_LABELS = 1024;
            public static int SCALE_LABELS = 2048;
            public static int PROMPT_BEFORE_DELETING = 4096; //points
            public static int SCALE_STROKE_WIDTH = 8192;

            // types
            private int polygon = 0, rect = 1, oval = 2, line = 3, freeline = 4, polyline = 5, noRoi = 6,
                freehand = 7, traced = 8, angle = 9, point = 10;

            private byte[] data;
            private string path;
            private MemoryStream ins;
            private string name;
            private int size;
            #endregion

            /** Constructs an RoiDecoder using a file path. */
            public RoiDecoder(string path)
            {
                this.path = path;
            }

            /** Constructs an RoiDecoder using a byte array. */
            public RoiDecoder(byte[] bytes, string name)
            {
                ins = new MemoryStream(bytes);
                this.name = name;
                this.size = bytes.Length;
            }

            /** Opens the ROI at the specified path. Returns null if there is an error. */
            public static ROI open(string path)
            {
                ROI roi = null;
                RoiDecoder rd = new RoiDecoder(path);
                roi = rd.getRoi();
                return roi;
            }

            /** Returns the ROI. */
            public ROI getRoi()
            {
                ROI roi = new ROI();
                data = File.ReadAllBytes(path);
                size = data.Length;
                if (getByte(0) != 73 || getByte(1) != 111)  //"Iout"
                    throw new IOException("This is not an ImageJ ROI");
                int version = getShort(VERSION_OFFSET);
                int type = getByte(TYPE);
                int subtype = getShort(SUBTYPE);
                int top = getShort(TOP);
                int left = getShort(LEFT);
                int bottom = getShort(BOTTOM);
                int right = getShort(RIGHT);
                int width = right - left;
                int height = bottom - top;
                int n = getUnsignedShort(N_COORDINATES);
                if (n == 0)
                    n = getInt(SIZE);
                int options = getShort(OPTIONS);
                int position = getInt(POSITION);
                int hdr2Offset = getInt(HEADER2_OFFSET);
                int channel = 0, slice = 0, frame = 0;
                int overlayLabelColor = 0;
                int overlayFontSize = 0;
                int group = 0;
                int imageOpacity = 0;
                int imageSize = 0;
                bool subPixelResolution = (options & SUB_PIXEL_RESOLUTION) != 0 && version >= 222;
                bool drawOffset = subPixelResolution && (options & DRAW_OFFSET) != 0;
                bool scaleStrokeWidth = true;
                if (version >= 228)
                    scaleStrokeWidth = (options & SCALE_STROKE_WIDTH) != 0;

                bool subPixelRect = version >= 223 && subPixelResolution && (type == rect || type == oval);
                double xd = 0.0, yd = 0.0, widthd = 0.0, heightd = 0.0;
                if (subPixelRect)
                {
                    xd = getFloat(XD);
                    yd = getFloat(YD);
                    widthd = getFloat(WIDTHD);
                    heightd = getFloat(HEIGHTD);
                }

                if (hdr2Offset > 0 && hdr2Offset + IMAGE_SIZE + 4 <= size)
                {
                    channel = getInt(hdr2Offset + C_POSITION);
                    slice = getInt(hdr2Offset + Z_POSITION);
                    frame = getInt(hdr2Offset + T_POSITION);
                    overlayLabelColor = getInt(hdr2Offset + OVERLAY_LABEL_COLOR);
                    overlayFontSize = getShort(hdr2Offset + OVERLAY_FONT_SIZE);
                    imageOpacity = getByte(hdr2Offset + IMAGE_OPACITY);
                    imageSize = getInt(hdr2Offset + IMAGE_SIZE);
                    group = getByte(hdr2Offset + GROUP);
                }

                if (name != null && name.EndsWith(".roi"))
                    name = name.Substring(0, name.Length - 4);
                bool isComposite = getInt(SHAPE_ROI_SIZE) > 0;


                /*
                if (isComposite)
                {
                    roi = getShapeRoi();
                    if (version >= 218)
                        getStrokeWidthAndColor(roi, hdr2Offset, scaleStrokeWidth);
                    roi.coord.Z = position;
                    if (channel > 0 || slice > 0 || frame > 0)
                    {
                        roi.coord.C = channel; roi.coord.Z = slice; roi.coord.T = frame;
                    }
                    decodeOverlayOptions(roi, version, options, overlayLabelColor, overlayFontSize);
                    if (version >= 224)
                    {
                        string props = getRoiProps();
                        if (props != null)
                            roi.properties = props;
                    }
                    if (version >= 228 && group > 0)
                        roi.serie = group;
                    return roi;
                }
                */
                switch (type)
                {
                    case 1: //BoundingBox
                        if (subPixelRect)
                            roi = ROI.CreateRectangle(new ZCT(slice - 1, channel - 1, frame - 1), xd, yd, widthd, heightd);
                        else
                            roi = ROI.CreateRectangle(new ZCT(slice - 1, channel - 1, frame - 1), left, top, width, height);
                        int arcSize = getShort(ROUNDED_RECT_ARC_SIZE);
                        if (arcSize > 0)
                            throw new NotSupportedException("Type rounded rectangle not supported.");
                        break;
                    case 2: //Ellipse
                        if (subPixelRect)
                            roi = ROI.CreateEllipse(new ZCT(slice - 1, channel - 1, frame - 1), xd, yd, widthd, heightd);
                        else
                            roi = ROI.CreateEllipse(new ZCT(slice - 1, channel - 1, frame - 1), left, top, width, height);
                        break;
                    case 3: //Line
                        float x1 = getFloat(X1);
                        float y1 = getFloat(Y1);
                        float x2 = getFloat(X2);
                        float y2 = getFloat(Y2);

                        if (subtype == ARROW)
                        {
                            throw new NotSupportedException("Type arrow not supported.");
                            /*
                            roi = new Arrow(x1, y1, x2, y2);
                            ((Arrow)roi).setDoubleHeaded((options & DOUBLE_HEADED) != 0);
                            ((Arrow)roi).setOutline((options & OUTLINE) != 0);
                            int style = getByte(ARROW_STYLE);
                            if (style >= Arrow.FILLED && style <= Arrow.BAR)
                                ((Arrow)roi).setStyle(style);
                            int headSize = getByte(ARROW_HEAD_SIZE);
                            if (headSize >= 0 && style <= 30)
                                ((Arrow)roi).setHeadSize(headSize);
                            */
                        }
                        else
                        {
                            roi = ROI.CreateLine(new ZCT(slice, channel, frame), new PointD(x1, y1), new PointD(x2, y2));
                            //roi.setDrawOffset(drawOffset);
                        }

                        break;
                    case 0:
                    case 5:
                    case 6:
                    case 7:
                    case 8:
                    case 9:
                    case 10:
                        //IJ.log("type: "+type);
                        //IJ.log("n: "+n);
                        //ij.IJ.log("rect: "+left+","+top+" "+width+" "+height);
                        if (n == 0 || n < 0) break;
                        int[] x = new int[n];
                        int[] y = new int[n];
                        float[] xf = null;
                        float[] yf = null;
                        int base1 = COORDINATES;
                        int base2 = base1 + 2 * n;
                        int xtmp, ytmp;
                        for (int i = 0; i < n; i++)
                        {
                            xtmp = getShort(base1 + i * 2);
                            if (xtmp < 0) xtmp = 0;
                            ytmp = getShort(base2 + i * 2);
                            if (ytmp < 0) ytmp = 0;
                            x[i] = left + xtmp;
                            y[i] = top + ytmp;
                        }
                        if (subPixelResolution)
                        {
                            xf = new float[n];
                            yf = new float[n];
                            base1 = COORDINATES + 4 * n;
                            base2 = base1 + 4 * n;
                            for (int i = 0; i < n; i++)
                            {
                                xf[i] = getFloat(base1 + i * 4);
                                yf[i] = getFloat(base2 + i * 4);
                            }
                        }
                        if (type == point)
                        {
                            //TODO implement non subpizel ROI
                            if (subPixelResolution)
                            {
                                roi.AddPoints(xf, yf);
                            }
                            else
                                roi.AddPoints(x, y);
                            if (version >= 226)
                            {
                                //((PointRoi)roi).setPointType(getByte(POINT_TYPE));
                                roi.strokeWidth = getShort(STROKE_WIDTH);
                            }
                            //if ((options & SHOW_LABELS) != 0 && !ij.Prefs.noPointLabels)
                            //    ((PointRoi)roi).setShowLabels(true);
                            //if ((options & PROMPT_BEFORE_DELETING) != 0)
                            //    ((PointRoi)roi).promptBeforeDeleting(true);
                            roi.type = ROI.Type.Point;
                            break;
                        }
                        if (type == polygon)
                            roi.type = ROI.Type.Polygon;
                        else if (type == freehand)
                        {
                            roi.type = ROI.Type.Freeform;
                            if (subtype == ELLIPSE || subtype == ROTATED_RECT)
                            {
                                throw new NotSupportedException("ROI type not supported.");
                                /*
                                double ex1 = getFloat(X1);
                                double ey1 = getFloat(Y1);
                                double ex2 = getFloat(X2);
                                double ey2 = getFloat(Y2);
                                double param = getFloat(FLOAT_PARAM);
                                if (subtype == ROTATED_RECT)
                                    roi = new RotatedRectRoi(ex1, ey1, ex2, ey2, param);
                                else
                                    roi = new EllipseRoi(ex1, ey1, ex2, ey2, param);
                                break;
                                */
                            }
                        }
                        else if (type == traced)
                            roi.type = ROI.Type.Polyline;
                        else if (type == polyline)
                            roi.type = ROI.Type.Polyline;
                        else if (type == freeline)
                            roi.type = ROI.Type.Polyline;
                        else if (type == angle)
                            roi.type = ROI.Type.Point;
                        else
                            roi.type = ROI.Type.Freeform;
                        if (subPixelResolution)
                        {
                            roi.AddPoints(xf, yf);
                            //roi = new PolygonRoi(xf, yf, n, roiType);
                            //roi.setDrawOffset(drawOffset);
                        }
                        else
                            roi.AddPoints(x, y);
                        break;
                    default:
                        throw new IOException("Unrecognized ROI type: " + type);
                }
                if (roi == null)
                    return null;
                roi.roiName = getRoiName();

                // read stroke width, stroke color and fill color (1.43i or later)
                if (version >= 218)
                {
                    getStrokeWidthAndColor(roi, hdr2Offset, scaleStrokeWidth);
                    /*
                    if (type == point)
                        roi.setStrokeWidth(0);
                    bool splineFit = (options & SPLINE_FIT) != 0;
                    if (splineFit && roi instanceof PolygonRoi)
				            ((PolygonRoi)roi).fitSpline();
                    */
                }

                if (version >= 218 && subtype == TEXT)
                {
                    getTextRoi(roi, version);
                    roi.type = ROI.Type.Label;
                }
                /*
                if (version >= 221 && subtype == IMAGE)
                    roi = getImageRoi(roi, imageOpacity, imageSize, options);
                
                if (version >= 224)
                {
                    string props = getRoiProps();
                    if (props != null)
                        roi.setProperties(props);
                }

                if (version >= 227)
                {
                    int[] counters = getPointCounters(n);
                    if (counters != null && (roi instanceof PointRoi))
				            ((PointRoi)roi).setCounters(counters);
                }
                */
                // set group (1.52t or later)
                if (version >= 228 && group > 0)
                    roi.serie = group;

                roi.coord.Z = position;
                if (channel > 0 || slice > 0 || frame > 0)
                    roi.coord = new ZCT(slice - 1, channel - 1, frame - 1); //-1 because our ROI coordinates are 0 based
                //decodeOverlayOptions(roi, version, options, overlayLabelColor, overlayFontSize);

                //We convert pixel to subpixel

                for (int i = 0; i < roi.Points.Count; i++)
                {
                    PointD pd = ImageView.SelectedImage.ToStageSpace(roi.Points[i]);
                    roi.Points[i] = pd;
                    roi.UpdateBoundingBox();
                }

                if (roi.type == ROI.Type.Polygon || roi.type == ROI.Type.Freeform)
                    roi.closed = true;
                return roi;
            }
            /*
            void decodeOverlayOptions(ROI roi, int version, int options, int color, int fontSize)
            {
                
                Overlay proto = new Overlay();
                proto.drawLabels((options & OVERLAY_LABELS) != 0);
                proto.drawNames((options & OVERLAY_NAMES) != 0);
                proto.drawBackgrounds((options & OVERLAY_BACKGROUNDS) != 0);
                if (version >= 220 && color != 0)
                    proto.setLabelColor(new Color(color));
                bool bold = (options & OVERLAY_BOLD) != 0;
                bool scalable = (options & SCALE_LABELS) != 0;
                if (fontSize > 0 || bold || scalable)
                {
                    proto.setLabelFont(new Font("SansSerif", bold ? Font.BOLD : Font.PLAIN, fontSize), scalable);
                }
                roi.setPrototypeOverlay(proto);
                
            }
            */
            /// It reads the stroke width and color from the ROI header
            /// 
            /// @param ROI The ROI object that is being created
            /// @param hdr2Offset The offset of the second header.
            /// @param scaleStrokeWidth if true, the stroke width is scaled by the magnification factor.
            void getStrokeWidthAndColor(ROI roi, int hdr2Offset, bool scaleStrokeWidth)
            {
                double strokeWidth = getShort(STROKE_WIDTH);
                if (hdr2Offset > 0)
                {
                    double strokeWidthD = getFloat(hdr2Offset + FLOAT_STROKE_WIDTH);
                    if (strokeWidthD > 0.0)
                        strokeWidth = strokeWidthD;
                }
                if (strokeWidth > 0.0)
                {
                    roi.strokeWidth = strokeWidth;
                }
                int strokeColor = getInt(STROKE_COLOR);
                if (strokeColor != 0)
                {
                    byte[] bts = BitConverter.GetBytes(strokeColor);
                    Color c = Color.FromArgb(bts[0], bts[1], bts[2], bts[3]);
                    roi.strokeColor = c;
                }
                int fillColor = getInt(FILL_COLOR);
                if (fillColor != 0)
                {
                    byte[] bts = BitConverter.GetBytes(strokeColor);
                    Color c = Color.FromArgb(bts[0], bts[1], bts[2], bts[3]);
                    roi.fillColor = c;
                }
            }
            /*
            public ROI getShapeRoi()
            {
		        int type = getByte(TYPE);
		        if (type!=rect)
			        throw new NotSupportedException("Invalid composite ROI type");
                int top = getShort(TOP);
                int left = getShort(LEFT);
                int bottom = getShort(BOTTOM);
                int right = getShort(RIGHT);
                int width = right - left;
                int height = bottom - top;
                int n = getInt(SHAPE_ROI_SIZE);

                ROI roi = new ROI();
                float[] shapeArray = new float[n];
                int bas = COORDINATES;
                for (int i = 0; i < n; i++)
                {
                    shapeArray[i] = getFloat(bas);
                    bas += 4;
                }
                roi = new ShapeRoi(shapeArray);
                roi.setName(getRoiName());
                return roi;
            }
	        */
            /// It reads the font name, font size, and text from the ROI file and sets the font and text
            /// properties of the ROI object
            /// 
            /// @param ROI The ROI object that is being created.
            /// @param version 225
            void getTextRoi(ROI roi, int version)
            {
                Rectangle r = roi.BoundingBox.ToRectangleInt();
                int hdrSize = 64;
                int size = getInt(hdrSize);
                int styleAndJustification = getInt(hdrSize + 4);
                int style = styleAndJustification & 255;
                int justification = (styleAndJustification >> 8) & 3;
                bool drawStringMode = (styleAndJustification & 1024) != 0;
                int nameLength = getInt(hdrSize + 8);
                int textLength = getInt(hdrSize + 12);
                char[] name = new char[nameLength];
                char[] text = new char[textLength];
                for (int i = 0; i < nameLength; i++)
                    name[i] = (char)getShort(hdrSize + 16 + i * 2);
                for (int i = 0; i < textLength; i++)
                    text[i] = (char)getShort(hdrSize + 16 + nameLength * 2 + i * 2);
                double angle = version >= 225 ? getFloat(hdrSize + 16 + nameLength * 2 + textLength * 2) : 0f;
                //Font font = new Font(new string(name), style, size);
                string fam = new string(name);
                roi.family = fam;
                roi.fontSize = size;
                roi.Text = new string(text);
                /*
                if (roi.subPixel)
                {
                    RectangleD fb = roi.BoundingBox;
                    roi2 = new TextRoi(fb.getX(), fb.getY(), fb.getWidth(), fb.getHeight(), new string(text), font);
                }
                else
                    roi2 = new TextRoi(r.x, r.y, r.width, r.height, new string(text), font);

                roi.strokeColor
                roi2.setFillColor(roi.getFillColor());
                roi2.setName(getRoiName());
                roi2.setJustification(justification);
                roi2.setDrawStringMode(drawStringMode);
                roi2.setAngle(angle);
                return roi2;
                */
            }

           /// It reads the name of the ROI from the file
           /// 
           /// @return The name of the ROI.
            string getRoiName()
            {
                string fileName = name;
                int hdr2Offset = getInt(HEADER2_OFFSET);
                if (hdr2Offset == 0)
                    return fileName;
                int offset = getInt(hdr2Offset + NAME_OFFSET);
                int Length = getInt(hdr2Offset + NAME_LENGTH);
                if (offset == 0 || Length == 0)
                    return fileName;
                if (offset + Length * 2 > size)
                    return fileName;
                char[] namem = new char[Length];
                for (int i = 0; i < Length; i++)
                    namem[i] = (char)getShort(offset + i * 2);
                return new string(namem);
            }

           /// It reads the ROI properties from the file and returns them as a string
           /// 
           /// @return A string of characters.
            string getRoiProps()
            {
                int hdr2Offset = getInt(HEADER2_OFFSET);
                if (hdr2Offset == 0)
                    return null;
                int offset = getInt(hdr2Offset + ROI_PROPS_OFFSET);
                int Length = getInt(hdr2Offset + ROI_PROPS_LENGTH);
                if (offset == 0 || Length == 0)
                    return null;
                if (offset + Length * 2 > size)
                    return null;
                char[] props = new char[Length];
                for (int i = 0; i < Length; i++)
                    props[i] = (char)getShort(offset + i * 2);
                return new string(props);
            }

            /// > Reads the point counters from the file
            /// 
            /// @param n number of points
            /// 
            /// @return The number of points in the polygon.
            int[] getPointCounters(int n)
            {
                int hdr2Offset = getInt(HEADER2_OFFSET);
                if (hdr2Offset == 0)
                    return null;
                int offset = getInt(hdr2Offset + COUNTERS_OFFSET);
                if (offset == 0)
                    return null;
                if (offset + n * 4 > data.Length)
                    return null;
                int[] counters = new int[n];
                for (int i = 0; i < n; i++)
                    counters[i] = getInt(offset + i * 4);
                return counters;
            }


            /// It returns the value of the byte at the specified index in the data array
            /// 
            /// @param bas The base address of the byte to be read.
            /// 
            /// @return The byte at the given index.
            int getByte(int bas)
            {
                return data[bas] & 255;
            }

           /// > It reads two bytes from the data array, converts them to an integer, and returns the
           /// integer
           /// 
           /// @param bas the starting position of the data in the byte array
           /// 
           /// @return The value of the short at the specified index.
            int getShort(int bas)
            {
                int b0 = data[bas] & 255;
                int b1 = data[bas + 1] & 255;
                int n = (short)((b0 << 8) + b1);
                if (n < -5000)
                    n = (b0 << 8) + b1; // assume n>32767 and unsigned
                return n;
            }

           /// It returns the unsigned short value of the data at the given index.
           /// 
           /// @param bas The base address of the data.
           /// 
           /// @return The value of the two bytes at the given index.
            int getUnsignedShort(int bas)
            {
                int b0 = data[bas] & 255;
                int b1 = data[bas + 1] & 255;
                return (b0 << 8) + b1;
            }

            /// It takes a byte array and an integer as input, and returns an integer
            /// 
            /// @param bas The base address of the data.
            /// 
            /// @return the value of the integer at the given base.
            int getInt(int bas)
            {
                int b0 = data[bas] & 255;
                int b1 = data[bas + 1] & 255;
                int b2 = data[bas + 2] & 255;
                int b3 = data[bas + 3] & 255;
                return ((b0 << 24) + (b1 << 16) + (b2 << 8) + b3);
            }

            /// It takes a base address, reads 4 bytes from that address, converts those 4 bytes into a float, and
            /// returns the float
            /// 
            /// @param bas The base address of the value you want to read.
            /// 
            /// @return The float value of the integer at the base address.
            float getFloat(int bas)
            {
                //return BitConverter.ToSingle(getInt(bas));
                byte[] bytes = BitConverter.GetBytes(getInt(bas));
                return BitConverter.ToSingle(bytes, 0);
            }

            /// It takes a byte array and returns a ROI object
            /// 
            /// @param bytes byte array of the ROI
            /// 
            /// @return A ROI object.
            public static ROI openFromByteArray(byte[] bytes)
            {
                ROI roi = null;
                if (bytes == null || bytes.Length == 0)
                    return roi;
                try
                {
                    RoiDecoder decoder = new RoiDecoder(bytes, null);
                    roi = decoder.getRoi();
                }
                catch (IOException e)
                {
                    return null;
                }
                return roi;
            }

        }

        /// > It converts the ROI type to the ImageJ type
        /// 
        /// @param ROI The ROI object to be converted.
        /// 
        /// @return The ROI type is being returned.
        static int GetImageJType(ROI roi)
        {
            //private int polygon = 0, rect = 1, oval = 2, line = 3, freeline = 4, polyline = 5, noRoi = 6, freehand = 7,
            //    traced = 8, angle = 9, point = 10;
            switch (roi.type)
            {
                case ROI.Type.Rectangle:
                    return 1;
                case ROI.Type.Point:
                    return 10;
                case ROI.Type.Line:
                    return 3;
                case ROI.Type.Polygon:
                    return 0;
                case ROI.Type.Polyline:
                    return 5;
                case ROI.Type.Freeform:
                    return 7;
                case ROI.Type.Ellipse:
                    return 2;
                case ROI.Type.Label:
                default:
                    return 0;
            }
        }

        /// It takes an ROI object and returns the x and y coordinates of the points in the ROI
        /// 
        /// @param ROI Region of Interest
        /// @param xp x-coordinates of the points in the ROI
        /// @param yp y-coordinates of the points in the ROI
        static void GetPointsXY(ROI roi, out int[] xp, out int[] yp)
        {
            int[] x = new int[roi.Points.Count];
            int[] y = new int[roi.Points.Count];
            for (int i = 0; i < roi.Points.Count; i++)
            {
                PointD pd = ImageView.SelectedImage.ToImageSpace(roi.Points[i]);
                x[i] = (int)pd.X;
                y[i] = (int)pd.Y;
            }
            xp = x;
            yp = y;

        }

        /// The function takes an ROI and returns the X and Y coordinates of the ROI in image space
        /// 
        /// @param ROI Region of Interest
        /// @param x The x coordinate of the ROI
        /// @param y The y-coordinate of the ROI.
        static void GetXY(ROI roi, out float x, out float y)
        {
            PointD pd = ImageView.SelectedImage.ToImageSpace(new PointD(roi.X, roi.Y));
            x = (float)pd.X;
            y = (float)pd.Y;
        }
       /// > This function takes a ROI and returns the width and height of the ROI in pixels
       /// 
       /// @param ROI The ROI object that you want to get the width and height of.
       /// @param w width of the rectangle
       /// @param h height of the rectangle
        static void GetWH(ROI roi, out float w, out float h)
        {
            w = (float)ImageView.SelectedImage.ToImageSizeX(roi.W);
            h = (float)ImageView.SelectedImage.ToImageSizeY(roi.H);
        }
        /// It shifts the value right by one bit, then shifts it right again by the number of positions
        /// specified by the pos parameter
        /// 
        /// @param value The value to be shifted.
        /// @param pos the position of the bit to be moved
        /// 
        /// @return The value of the bit at the position specified.
        static int rightMove(int value, int pos)
        {
            if (pos != 0)
            {
                int mask = 0x7fffffff;
                value >>= 1;
                value &= mask;
                value >>= pos - 1;
            }
            return value;
        }
        /* It takes a ROI object and writes it to a file */
        public class RoiEncoder
        {
            static int HEADER_SIZE = 64;
            static int HEADER2_SIZE = 64;
            static int VERSION = 228; // v1.52t (roi groups, scale stroke width)
            private string path;
            private FileStream f;
            private int polygon = 0, rect = 1, oval = 2, line = 3, freeline = 4, polyline = 5, noRoi = 6, freehand = 7,
                traced = 8, angle = 9, point = 10;
            private byte[] data;
            private string roiName;
            private int roiNameSize;
            private string roiProps;
            private int roiPropsSize;
            private int countersSize;
            private int[] counters;
            private bool subres = true;

            /** Creates an RoiEncoder using the specified path. */
            public RoiEncoder(String path)
            {
                this.path = path;
            }

            /** Creates an RoiEncoder using the specified OutputStream. */
            public RoiEncoder(FileStream f)
            {
                this.f = f;
            }

            /** Saves the specified ROI as a file, returning 'true' if successful. */
            public static bool save(ROI roi, String path)
            {
                RoiEncoder re = new RoiEncoder(path);
                try
                {
                    re.write(roi);
                }
                catch (IOException e)
                {
                    return false;
                }
                return true;
            }

            /** Save the Roi to the file of stream. */
            public void write(ROI roi)
            {
                if (f != null)
                {
                    write(roi, f);

                }
                else
                {
                    f = new FileStream(path, FileMode.Create);
                    write(roi, f);
                    f.Close();
                }
            }

            /** Saves the specified ROI as a byte array. 
            public static byte[] saveAsByteArray(ROI roi)
            {
                if (roi == null) return null;
                byte[] bytes = null;
                try
                {
                    MemoryStream outs = new MemoryStream(4096);
                    RoiEncoder encoder = new RoiEncoder(path);
                    encoder.write(roi);
			        outs.close();
                    bytes = out.toByteArray();
                }
                catch (IOException e)
                {
                    return null;
                }
                return bytes;
            }
            */
            /// It takes a ROI object and writes it to a file
            /// 
            /// @param ROI The ROI object to be saved
            /// @param FileStream f
            /// 
            /// @return The data is being returned as a byte array.
            void write(ROI roi, FileStream f)
            {
                RectangleD r = new RectangleD(roi.BoundingBox.X, roi.BoundingBox.Y, roi.BoundingBox.W, roi.BoundingBox.H);
                //if (r.width > 60000 || r.height > 60000 || r.x > 60000 || r.y > 60000)
                //    roi.enableSubPixelResolution();
                //int roiType = GetImageJType(roi);
                int type = GetImageJType(roi);
                int options = 0;
                //if (roi.getScaleStrokeWidth())
                //    options |= RoiDecoder.SCALE_STROKE_WIDTH;
                roiName = roi.Text;
                if (roiName != null)
                    roiNameSize = roiName.Length * 2;
                else
                    roiNameSize = 0;

                roiProps = roi.properties;
                if (roiProps != null)
                    roiPropsSize = roiProps.Length * 2;
                else
                    roiPropsSize = 0;
                /*
                switch (roiType) {
                    case Roi.POLYGON: type = polygon; break;
                    case Roi.FREEROI: type = freehand; break;
                    case Roi.TRACED_ROI: type = traced; break;
                    case Roi.OVAL: type = oval; break;
                    case Roi.LINE: type = line; break;
                    case Roi.POLYLINE: type = polyline; break;
                    case Roi.FREELINE: type = freeline; break;
                    case Roi.ANGLE: type = angle; break;
                    case Roi.COMPOSITE: type = rect; break; // shape array size (36-39) will be >0 to indicate composite type
                    case Roi.POINT: type = point; break;
                    default: type = rect; break;
                }
                */
                /*
                if (roiType == Roi.COMPOSITE) {
                    saveShapeRoi(roi, type, f, options);
                    return;
                }
                */
                int n = 0;
                int[]
                x = null, y = null;
                float[]
                xf = null, yf = null;
                int floatSize = 0;
                //if (roi instanceof PolygonRoi) {
                //PolygonRoi proi = (PolygonRoi)roi;
                //Polygon p = proi.getNonSplineCoordinates();
                n = roi.Points.Count; //p.npoints;
                //x = p.xpoints;
                //y = p.ypoints;
                GetPointsXY(roi, out x, out y);
                if (subres)
                {
                    /*
                    if (proi.isSplineFit())
                        fp = proi.getNonSplineFloatPolygon();
                    else
                        fp = roi.getFloatPolygon();
                    if (n == fp.npoints)
                    {
                        options |= RoiDecoder.SUB_PIXEL_RESOLUTION;
                        if (roi.getDrawOffset())
                            options |= RoiDecoder.DRAW_OFFSET;
                        xf = fp.xpoints;
                        yf = fp.ypoints;
                        floatSize = n * 8;
                    }
                    */
                }


                countersSize = 0;
                /*
                if (roi instanceof PointRoi) {
                    counters = ((PointRoi)roi).getCounters();
                    if (counters != null && counters.length >= n)
                        countersSize = n * 4;
                }
                */
                data = new byte[HEADER_SIZE + HEADER2_SIZE + n * 4 + floatSize + roiNameSize + roiPropsSize + countersSize];
                data[0] = 73; data[1] = 111; data[2] = 117; data[3] = 116; // "Iout"
                putShort(RoiDecoder.VERSION_OFFSET, VERSION);
                data[RoiDecoder.TYPE] = (byte)type;
                float px, py, pw, ph;
                GetXY(roi, out px, out py);
                GetWH(roi, out pw, out ph);
                putShort(RoiDecoder.TOP, (int)py);
                putShort(RoiDecoder.LEFT, (int)px);
                putShort(RoiDecoder.BOTTOM, (int)(py + ph));
                putShort(RoiDecoder.RIGHT, (int)(px + pw));
                var PointsImage = ImageView.SelectedImage.ToImageSpace(roi.Points);
                if (subres && (type == rect || type == oval))
                {
                    //FloatPolygon p = null;
                    /*
                    if (roi instanceof OvalRoi)
				            p = ((OvalRoi)roi).getFloatPolygon4();
                        else
                    {
                        int d = roi.getCornerDiameter();
                        if (d > 0)
                        {
                            roi.setCornerDiameter(0);
                            p = roi.getFloatPolygon();
                            roi.setCornerDiameter(d);
                        }
                        else
                            p = roi.getFloatPolygon();
                    }
                        */   
                    if (roi.Points.Count == 4)
                    {
                        putFloat(RoiDecoder.XD, (float)PointsImage[0].X);
                        putFloat(RoiDecoder.YD, (float)PointsImage[0].Y);
                        //putFloat(RoiDecoder.WIDTHD, p.xpoints[1] - roi.Points[0]);
                        //putFloat(RoiDecoder.HEIGHTD, p.ypoints[2] - p.ypoints[1]);
                        putFloat(RoiDecoder.WIDTHD, (float)PointsImage[1].X - (float)PointsImage[0].X);
                        putFloat(RoiDecoder.HEIGHTD, (float)PointsImage[2].Y - (float)PointsImage[1].Y);
                        options |= RoiDecoder.SUB_PIXEL_RESOLUTION;
                        putShort(RoiDecoder.OPTIONS, options);
                    }
                }
                if (n > 65535 && type != point)
                {
                    if (type == polygon || type == freehand || type == traced)
                    {
                        //String name = roi.Text;
                        //roi = new ShapeRoi(roi);
                        //if (name != null) roi.setName(name);
                        saveShapeRoi(roi, rect, f, options);
                        return;
                    }
                    //ij.IJ.beep();
                    //ij.IJ.log("Non-polygonal selections with more than 65k points cannot be saved.");
                    n = 65535;
                }
                if (type == point && n > 65535)
                    putInt(RoiDecoder.SIZE, n);
                else
                    putShort(RoiDecoder.N_COORDINATES, n);
                putInt(RoiDecoder.POSITION, roi.coord.Z);

                /*
                if (type == rect)
                {
                    int arcSize = roi.getCornerDiameter();
                    if (arcSize > 0)
                        putShort(RoiDecoder.ROUNDED_RECT_ARC_SIZE, arcSize);
                }
                */

                if (type == line) //(roi instanceof Line) 
                {
                    //Line line = (Line)roi;
                    putFloat(RoiDecoder.X1, (float)PointsImage[0].X);
                    putFloat(RoiDecoder.Y1, (float)PointsImage[0].Y);
                    putFloat(RoiDecoder.X2, (float)PointsImage[1].X);
                    putFloat(RoiDecoder.Y2, (float)PointsImage[1].Y);
                    /*
                    if (roi instanceof Arrow) {
                        putShort(RoiDecoder.SUBTYPE, RoiDecoder.ARROW);
                        if (((Arrow)roi).getDoubleHeaded())
                            options |= RoiDecoder.DOUBLE_HEADED;
                        if (((Arrow)roi).getOutline())
                            options |= RoiDecoder.OUTLINE;
                        putShort(RoiDecoder.OPTIONS, options);
                        putByte(RoiDecoder.ARROW_STYLE, ((Arrow)roi).getStyle());
                        putByte(RoiDecoder.ARROW_HEAD_SIZE, (int)((Arrow)roi).getHeadSize());
                    } else
                    {
                        if (roi.getDrawOffset())
                            options |= RoiDecoder.SUB_PIXEL_RESOLUTION + RoiDecoder.DRAW_OFFSET;
                    }
                    */
                }

                if (type == point)
                {
                    //PointRoi point = (PointRoi)roi;
                    putByte(RoiDecoder.POINT_TYPE, 1);//point.getPointType());
                    putShort(RoiDecoder.STROKE_WIDTH, (int)roi.strokeWidth);
                    /*
                    if (point.getShowLabels())
                        options |= RoiDecoder.SHOW_LABELS;
                    if (point.promptBeforeDeleting())
                        options |= RoiDecoder.PROMPT_BEFORE_DELETING;
                    */
                }

                if (type == oval)
                {
                    /*
                    double[] p = null;
                    if (roi instanceof RotatedRectRoi) {
                        putShort(RoiDecoder.SUBTYPE, RoiDecoder.ROTATED_RECT);
                        p = ((RotatedRectRoi)roi).getParams();
                    } else
                    {
                        */
                    putShort(RoiDecoder.SUBTYPE, RoiDecoder.ELLIPSE);
                    //p = ((EllipseRoi)roi).getParams();
                    //}
                    float fx, fy, fw, fh;
                    GetXY(roi, out fx, out fy);
                    GetWH(roi, out fw, out fh);
                    putFloat(RoiDecoder.X1, fx);
                    putFloat(RoiDecoder.Y1, fy);
                    putFloat(RoiDecoder.X2, fw);
                    putFloat(RoiDecoder.Y2, fh);
                    //putFloat(RoiDecoder.FLOAT_PARAM, (float)p[4]);
                }

                // save stroke width, stroke color and fill color (1.43i or later)
                if (VERSION >= 218)
                {
                    saveStrokeWidthAndColor(roi);
                    /*
                    if ((roi instanceof PolygonRoi) && ((PolygonRoi)roi).isSplineFit()) {
                        options |= RoiDecoder.SPLINE_FIT;
                        putShort(RoiDecoder.OPTIONS, options);
                    }
                    */
                }

                if (roi.type == ROI.Type.Label)//(n == 0 && roi instanceof TextRoi)
                    saveTextRoi(roi);
                /*
                else if (n == 0 && roi instanceof ImageRoi)
			        options = saveImageRoi((ImageRoi)roi, options);
                */
                //else
                putHeader2(roi, HEADER_SIZE + n * 4 + floatSize);

                if (n > 0)
                {
                    int base1 = 64;
                    int base2 = base1 + 2 * n;
                    for (int i = 0; i < n; i++)
                    {
                        putShort(base1 + i * 2, (int)(x[i] - px));
                        putShort(base2 + i * 2, (int)(y[i] - py));
                    }
                    if (xf != null)
                    {
                        base1 = 64 + 4 * n;
                        base2 = base1 + 4 * n;
                        for (int i = 0; i < n; i++)
                        {
                            putFloat(base1 + i * 4, xf[i]);
                            putFloat(base2 + i * 4, yf[i]);
                        }
                    }
                }

                //saveOverlayOptions(roi, options);
                f.Write(data,0,data.Length);
            }

            /// It saves the stroke width and color of the ROI
            /// 
            /// @param ROI The ROI object that is being saved.
            void saveStrokeWidthAndColor(ROI roi)
            {
                //BasicStroke stroke = roi.getStroke();
                //if (stroke != null)
                putShort(RoiDecoder.STROKE_WIDTH, (int)roi.strokeWidth);
                Color strokeColor = roi.strokeColor;
                int intColor = (strokeColor.R << 16) | (strokeColor.G << 8) | (strokeColor.B);
                putInt(RoiDecoder.STROKE_COLOR, 0);
                Color fillColor = roi.fillColor;
                int intFillColor = (fillColor.R << 16) | (fillColor.G << 8) | (fillColor.B);
                putInt(RoiDecoder.FILL_COLOR, 0);
            }

            /// It writes the header of the ROI file, then writes the header2 of the ROI file, then
            /// writes the name of the ROI file, then writes the properties of the ROI file
            /// 
            /// @param ROI the ROI object
            /// @param type 0
            /// @param FileStream the file stream to write to
            /// @param options 0
            void saveShapeRoi(ROI roi, int type, FileStream f, int options)
            {
                //float[] shapeArray = ((ShapeRoi)roi).getShapeAsArray();
                //if (shapeArray == null) return;
                //BufferedOutputStream bout = new BufferedOutputStream(f);

                data = new byte[HEADER_SIZE + HEADER2_SIZE + roiNameSize + roiPropsSize];//shapeArray.length * 4 + roiNameSize + roiPropsSize];
                data[0] = 73; data[1] = 111; data[2] = 117; data[3] = 116; // "Iout"

                putShort(RoiDecoder.VERSION_OFFSET, VERSION);
                data[RoiDecoder.TYPE] = (byte)type;

                float x, y, w, h;
                GetXY(roi, out x, out y);
                GetWH(roi, out w, out h);
                putShort(RoiDecoder.TOP, (int)y);
                putShort(RoiDecoder.LEFT, (int)x);
                putShort(RoiDecoder.BOTTOM, (int)(y + h));
                putShort(RoiDecoder.RIGHT, (int)(x + w));
                putInt(RoiDecoder.POSITION, roi.coord.Z);
                ///putShort(16, n);
                //putInt(36, shapeArray.Length); // non-zero segment count indicate composite type
                if (VERSION >= 218)
                    saveStrokeWidthAndColor(roi);
                //saveOverlayOptions(roi, options);

                // handle the actual data: data are stored segment-wise, i.e.,
                // the type of the segment followed by 0-6 control point coordinates.
                /*
                int bas = 64;
                for (int i = 0; i < shapeArray.Length; i++)
                {
                    putFloat(bas, shapeArray[i]);
                    bas += 4;
                }
                */
                int hdr2Offset = HEADER_SIZE;// + shapeArray.Length * 4;
                //ij.IJ.log("saveShapeRoi: "+HEADER_SIZE+"  "+shapeArray.length);
                putHeader2(roi, hdr2Offset);
                f.Write(data, 0, data.Length);
                f.Flush();
            }

            /*
            void saveOverlayOptions(ROI roi, int options)
            {
                Overlay proto = roi.getPrototypeOverlay();
                if (proto.getDrawLabels())
                    options |= RoiDecoder.OVERLAY_LABELS;
                if (proto.getDrawNames())
                    options |= RoiDecoder.OVERLAY_NAMES;
                if (proto.getDrawBackgrounds())
                    options |= RoiDecoder.OVERLAY_BACKGROUNDS;
                Font font = proto.getLabelFont();
                if (font != null && font.getStyle() == Font.BOLD)
                    options |= RoiDecoder.OVERLAY_BOLD;
                if (proto.scalableLabels())
                    options |= RoiDecoder.SCALE_LABELS;
                putShort(RoiDecoder.OPTIONS, options);
            }
            */
            /// The function takes a ROI object and converts it to a byte array
            /// 
            /// @param ROI The ROI object
            void saveTextRoi(ROI roi)
            {
                //Font font = roi.getCurrentFont();
                string fontName = roi.family.ToString();
                int size = (int)roi.fontSize;
                int drawStringMode = 0; //roi.getDrawStringMode() ? 1024 : 0;
                int style = 0;//font.getStyle() + roi.getJustification() * 256 + drawStringMode;
                string text = roi.roiName;
                float angle = 0;
                int angleLength = 4;
                int fontNameLength = fontName.Length;
                int textLength = text.Length;
                int textRoiDataLength = 16 + fontNameLength * 2 + textLength * 2 + angleLength;
                byte[] data2 = new byte[HEADER_SIZE + HEADER2_SIZE + textRoiDataLength + roiNameSize + roiPropsSize];
                Array.Copy(data, 0, data2, 0, HEADER_SIZE);
                data = data2;
                putShort(RoiDecoder.SUBTYPE, RoiDecoder.TEXT);
                putInt(HEADER_SIZE, size);
                putInt(HEADER_SIZE + 4, style);
                putInt(HEADER_SIZE + 8, fontNameLength);
                putInt(HEADER_SIZE + 12, textLength);
                for (int i = 0; i < fontNameLength; i++)
                    putShort(HEADER_SIZE + 16 + i * 2, fontName.ElementAt(i));
                for (int i = 0; i < textLength; i++)
                    putShort(HEADER_SIZE + 16 + fontNameLength * 2 + i * 2, text.ElementAt(i));
                int hdr2Offset = HEADER_SIZE + textRoiDataLength;
                //ij.IJ.log("saveTextRoi: "+HEADER_SIZE+"  "+textRoiDataLength+"  "+fontNameLength+"  "+textLength);
                putFloat(hdr2Offset - angleLength, angle);
                putHeader2(roi, hdr2Offset);
            }
            /*
            private int saveImageRoi(ROI roi, int options)
            {
                byte[] bytes = roi.getSerializedImage();
                int imageSize = bytes.length;
                byte[] data2 = new byte[HEADER_SIZE + HEADER2_SIZE + imageSize + roiNameSize + roiPropsSize];
                System.arraycopy(data, 0, data2, 0, HEADER_SIZE);
                data = data2;
                putShort(RoiDecoder.SUBTYPE, RoiDecoder.IMAGE);
                for (int i = 0; i < imageSize; i++)
                    putByte(HEADER_SIZE + i, bytes[i] & 255);
                int hdr2Offset = HEADER_SIZE + imageSize;
                double opacity = roi.getOpacity();
                putByte(hdr2Offset + RoiDecoder.IMAGE_OPACITY, (int)(opacity * 255.0));
                putInt(hdr2Offset + RoiDecoder.IMAGE_SIZE, imageSize);
                if (roi.getZeroTransparent())
                    options |= RoiDecoder.ZERO_TRANSPARENT;
                putHeader2(roi, hdr2Offset);
                return options;
            }
            */
            /// It writes the header information of the ROI to the file
            /// 
            /// @param ROI the ROI object
            /// @param hdr2Offset the offset of the header2
            void putHeader2(ROI roi, int hdr2Offset)
            {
                //ij.IJ.log("putHeader2: "+hdr2Offset+" "+roiNameSize+"  "+roiName);
                putInt(RoiDecoder.HEADER2_OFFSET, hdr2Offset);
                putInt(hdr2Offset + RoiDecoder.C_POSITION, roi.coord.C + 1);
                putInt(hdr2Offset + RoiDecoder.Z_POSITION, roi.coord.Z + 1);
                putInt(hdr2Offset + RoiDecoder.T_POSITION, roi.coord.T + 1);
                //Overlay proto = roi.getPrototypeOverlay();
                Color overlayLabelColor = roi.strokeColor; //proto.getLabelColor();
                int intColor = (overlayLabelColor.R << 16) | (overlayLabelColor.G << 8) | (overlayLabelColor.B);
                //if (overlayLabelColor != null)
                putInt(hdr2Offset + RoiDecoder.OVERLAY_LABEL_COLOR, 0);
                //Font font = proto.getLabelFont();
                //if (font != null)
                putShort(hdr2Offset + RoiDecoder.OVERLAY_FONT_SIZE, (int)roi.fontSize);
                if (roiNameSize > 0)
                    putName(roi, hdr2Offset);
                double strokeWidth = roi.strokeWidth;
                //if (roi.getStroke() == null)
                //    strokeWidth = 0.0;
                putFloat(hdr2Offset + RoiDecoder.FLOAT_STROKE_WIDTH, (float)strokeWidth);
                if (roiPropsSize > 0)
                    putProps(roi, hdr2Offset);
                if (countersSize > 0)
                    putPointCounters(roi, hdr2Offset);
                putByte(hdr2Offset + RoiDecoder.GROUP, roi.serie);//roi.getGroup());
            }

            /// The function takes a ROI object, and an offset value, and writes the name of the ROI to
            /// the file at the offset
            /// 
            /// @param ROI the ROI object
            /// @param hdr2Offset the offset of the header2
            void putName(ROI roi, int hdr2Offset)
            {
                int offset = hdr2Offset + HEADER2_SIZE;
                int nameLength = roiNameSize / 2;
                putInt(hdr2Offset + RoiDecoder.NAME_OFFSET, offset);
                putInt(hdr2Offset + RoiDecoder.NAME_LENGTH, nameLength);
                for (int i = 0; i < nameLength; i++)
                    putShort(offset + i * 2, roiName.ElementAt(i));
            }

            /// The function `putProps` takes a ROI object and an integer offset as parameters. It then
            /// calculates the offset of the ROI properties, and the length of the ROI properties. It
            /// then writes the offset and length to the header, and then writes the ROI properties to
            /// the byte array
            /// 
            /// @param ROI the ROI object
            /// @param hdr2Offset the offset of the header2
            void putProps(ROI roi, int hdr2Offset)
            {
                int offset = hdr2Offset + HEADER2_SIZE + roiNameSize;
                int roiPropsLength = roiPropsSize / 2;
                putInt(hdr2Offset + RoiDecoder.ROI_PROPS_OFFSET, offset);
                putInt(hdr2Offset + RoiDecoder.ROI_PROPS_LENGTH, roiPropsLength);
                for (int i = 0; i < roiPropsLength; i++)
                    putShort(offset + i * 2, roiProps.ElementAt(i));
            }

            /// > The function `putPointCounters` writes the counters of the ROI to the byte array
            /// 
            /// @param ROI the region of interest
            /// @param hdr2Offset the offset of the header2
            void putPointCounters(ROI roi, int hdr2Offset)
            {
                int offset = hdr2Offset + HEADER2_SIZE + roiNameSize + roiPropsSize;
                putInt(hdr2Offset + RoiDecoder.COUNTERS_OFFSET, offset);
                for (int i = 0; i < countersSize / 4; i++)
                    putInt(offset + i * 4, counters[i]);
                countersSize = 0;
            }

            /// It takes a base address and a value, and writes the value to the base address
            /// 
            /// @param bas The base address of the memory block.
            /// @param v The value to be written to the memory address.
            void putByte(int bas, int v)
            {
                data[bas] = (byte)v;
            }

            /// The function takes an integer value and shifts it right by 8 bits
            /// 
            /// @param bas the base address of the array
            /// @param v the value to be converted to a byte
            void putShort(int bas, int v)
            {
                //data[bas] = (byte)(v >>> 8);
                //data[bas] = (byte)UnsignedRightShift(v, 8);
                data[bas] = (byte)rightMove(v, 8);
                data[bas + 1] = (byte)v;
            }

            /// > It takes a float and converts it to a byte array, then it takes the first 4 bytes of
            /// the array and puts them into the data array
            /// 
            /// @param bas the base address of the data array
            /// @param v the float value to be converted
            void putFloat(int bas, float v)
            {
                byte[] bytes = BitConverter.GetBytes(v);
                int tmp = BitConverter.ToInt32(bytes, 0);
                //int tmp = BitConverter.SingleToInt32Bits(v);//Float.floatToIntBits(v);
                data[bas] = (byte)(tmp >> 24);
                data[bas + 1] = (byte)(tmp >> 16);
                data[bas + 2] = (byte)(tmp >> 8);
                data[bas + 3] = (byte)tmp;
            }

            /// It takes an integer and writes it to the byte array
            /// 
            /// @param bas The base address of the data array.
            /// @param i The integer to be converted to bytes.
            void putInt(int bas, int i)
            {
                data[bas] = (byte)(i >> 24);
                data[bas + 1] = (byte)(i >> 16);
                data[bas + 2] = (byte)(i >> 8);
                data[bas + 3] = (byte)i;
            }
        }

    }
}
