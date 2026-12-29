using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Globalization;
using System.Drawing;
using System.Diagnostics;
using System.Threading;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.IO;
using AForge;
using Point = AForge.Point;
using RectangleD = AForge.RectangleD;
using Bitmap = AForge.Bitmap;
using BioLib;
namespace BioImager
{
    internal sealed record CameraObjectivePyramidLevel(int ObjectiveIndex, string Name, PointD FieldSize,
        CameraScanGrid Grid)
    {
        internal (int Width, int Height) GetRasterSize(CameraFrameSize camera) =>
            Grid.GetRasterSize(camera.Width, camera.Height, FieldSize.X / camera.Width, FieldSize.Y / camera.Height);
    }

    /* It's a wrapper for the stage*/
    public class Stage
    {
        public static double minX;
        public static double maxX;
        public static double minY;
        public static double maxY;
        /* Creating a new instance of the Stage class. */
        public Stage(object st)
        {
            if (Properties.Settings.Default.LibPath.Contains("MTB"))
            {
                PointD d = GetPosition(true);
                x = d.X;
                y = d.Y;
                UpdateSWLimit();
            }
        }
        public Stage()
        {

        }

        private double x;
        private double y;
        public double X
        {
            get
            {
                return x;
            }
        }
        public double Y
        {
            get
            {
                return y;
            }
        }
        public int moveWait = 250;
        private void MoveWait()
        {
            Thread.Sleep(moveWait);
        }

        /// The function sets the position of the stage to the given coordinates
        /// 
        /// @param px x position in microns
        /// @param py y-coordinate
        public void SetPosition(double px, double py)
        {
            TrySetPosition(px, py);
        }

        internal bool TrySetPosition(double px, double py, bool refreshViewer = true)
        {
            if (Recorder.recordMicroscope)
                Recorder.AddLine("Microscope.Stage.SetPosition(" + px + "," + py + ");");
            x = px;
            y = py;
            bool moved = true;
            if(Properties.Settings.Default.PMicroscope)
            {
                moved = Microscope.pMicroscope.SetPosition(new PointD(px, py));
            }
            else
            if (Properties.Settings.Default.PycroManager)
            {
                MicroManager.SetPosition(new PointD(px, py));
            }
            else
            if (Properties.Settings.Default.LibPath.Contains("MTB"))
            {
                BioImager.MicroscopeConsole.RunCommand(new BioImager.MicroscopeConsole.Command(BioImager.MicroscopeConsole.Command.Type.SetStage, new double[]{px,py }));
            }
            else if (Properties.Settings.Default.LibPath.Contains("Prio"))
            {
                moved = Microscope.sdk.SetPosition(new PointD(px, py));
            }
            if (refreshViewer && App.viewer != null)
                App.viewer.UpdateView(true);
            return moved;
        }
       
        /// This function sets the position of the object to the given x and y coordinates
        /// 
        /// @param px The new x position of the object
        public void SetPositionX(double px)
        {
            x = px;
            SetPosition(px, y);
        }
        
       /// This function sets the position of the object to the given x and y coordinates
       /// 
       /// @param py The y position of the object
        public void SetPositionY(double py)
        {
            y = py;
            SetPosition(x, py);
        }
        
        /// This function returns the X position of the mouse cursor
        /// 
        /// @param update If true, the position will be updated before returning the value.
        /// 
        /// @return The position of the object in the X axis.
        public double GetPositionX(bool update)
        {
            x = GetPosition(update).X;
            return x;
        }
        
        /// GetPositionY() returns the Y coordinate of the current position of the mouse cursor
        /// 
        /// @param update If true, the position will be updated before returning the value.
        /// 
        /// @return The position of the object in the Y axis.
        public double GetPositionY(bool update)
        {
            y = GetPosition(update).Y;
            return y;
        }
        
       /// If the microscope is a Prior, get the position from the Prior SDK. If the microscope is a
       /// MTB, get the position from the MTB SDK. If the microscope is a Piezosystem, get the position
       /// from the Piezosystem SDK
       /// 
       /// @param update true if the position should be updated from the microscope, false if the
       /// position should be returned from the cache.
       /// 
       /// @return A PointD object.
        public PointD GetPosition(bool update)
        {
            if (Properties.Settings.Default.PMicroscope)
            {
                PointD pd;
                Microscope.pMicroscope.GetPosition(out pd,false);
                return pd;
            }
            else
            if (Properties.Settings.Default.PycroManager)
            {
                PointD pd;
                MicroManager.GetPosition(out pd, false);
                return pd;
            }
            else
            if (Properties.Settings.Default.LibPath.Contains("MTB"))
            {
                BioImager.MicroscopeConsole.Command com = BioImager.MicroscopeConsole.RunCommand
                    (new BioImager.MicroscopeConsole.Command(BioImager.MicroscopeConsole.Command.Type.GetStage,null));
                return new PointD(com.doubles[0], com.doubles[1]);
            }
            else if (Properties.Settings.Default.LibPath.Contains("Prio"))
            {
                return Microscope.sdk.GetPosition();
            }
            return new PointD(x, y);
        }
        
       /// Move the stage up by the specified  amount of microns
       /// 
        /// @param m The distance to move the stage in microns.
        public void MoveUp(double m)
        {
            double y = GetPositionY(true) - m;
            SetPositionY(y);
        }
       
        /// Move the stage down by the specified amount of microns
        /// 
        /// @param m The amount to move the object by.
        public void MoveDown(double m)
        {
            double y = GetPositionY(true) + m;
            SetPositionY(y);
        }
        
        /// Move the stage right by the specified amount of microns
        /// 
        /// @param m The amount to move the object by.
        public void MoveRight(double m)
        {
            double x = GetPositionX(true) + m;
            SetPositionX(x);
        }
        
        /// Move the stage left by the specified amount of microns
        /// 
        /// @param m The amount to move the object by.
        public void MoveLeft(double m)
        {
            double x = GetPositionX(true) - m;
            SetPositionX(x);
        }
        
        /// It gets the software limits of the microscope stage
        public void UpdateSWLimit()
        {
            if (Properties.Settings.Default.LibPath.Contains("MTB"))
            {
                BioImager.MicroscopeConsole.Command com = BioImager.MicroscopeConsole.RunCommand(
                    new BioImager.MicroscopeConsole.Command(BioImager.MicroscopeConsole.Command.Type.GetStageSWLimit, null));
                minX = com.doubles[0];
                minY = com.doubles[1];
                maxX = com.doubles[2];
                maxY = com.doubles[3];
            }
        }
       
        /// It sets the limits of the stage movement
        /// 
        /// @param xmin minimum x value
        /// @param xmax the maximum x value
        /// @param ymin -0.0025
        /// @param ymax -0.0015
        public void SetSWLimit(double xmin, double xmax, double ymin, double ymax)
        {
            if (Properties.Settings.Default.LibPath.Contains("MTB"))
            {
                BioImager.MicroscopeConsole.RunCommand(
                    new BioImager.MicroscopeConsole.Command(BioImager.MicroscopeConsole.Command.Type.SetStageSWLimit, 
                    new double[] {xmin,xmax,ymin,ymax}));
            }
            if (Recorder.recordMicroscope)
                Recorder.AddLine("Microscope.Focus.SetSWLimit(" + xmin + "," + xmax + "," + ymin + "," + ymax + ");");
        }
    }

    /* The Focus class is used to set and get the focus of the microscope */
    public class Focus
    {
        public static double upperLimit;
        public static double lowerLimit;
        private static double z;
        public Focus()
        {

        }

        /// Sets the z-axis based on microscope configuration.
        /// 
        /// @param f the focus value
        public void SetFocus(double f)
        {
            TrySetFocus(f);
        }

        internal bool TrySetFocus(double f)
        {
            if (Recorder.recordMicroscope)
                Recorder.AddLine("Microscope.Focus.SetFocus(" + f + ");");
            bool moved = true;
            if (Properties.Settings.Default.PMicroscope)
            {
                PointD p = Microscope.Stage.GetPosition(true);
                moved = Microscope.pMicroscope.SetPosition(new Point3D(p.X,p.Y,f));
            }
            else
            if (Properties.Settings.Default.PycroManager)
            {
                PointD p = Microscope.Stage.GetPosition(true);
                MicroManager.SetPosition(new Point3D(p.X, p.Y, f));
            }
            else
            if (Properties.Settings.Default.LibPath.Contains("MTB"))
            {
                BioImager.MicroscopeConsole.RunCommand(
                    new BioImager.MicroscopeConsole.Command(BioImager.MicroscopeConsole.Command.Type.SetFocus,new double[] { f}));
            }
            else if (Properties.Settings.Default.LibPath.Contains("Prio"))
            {
                Microscope.sdk.SetZ(f);
            }
            if (Automation.Properties.ContainsKey("SetFocus"))
            {
                Automation.SetProperty("SetFocus", f.ToString());
            }
            z = f;
            return moved;
        }

       /// This function returns the z-axis position
       /// 
       /// @return The z-axis position of the microscope.
        public double GetFocus()
        {
            return GetFocus(false);
        }

        /// If the microscope is a Prior, get the Z position from the SDK. If it's a MTB, get the Z
        /// position from the MTB SDK. If it's a PMicroscope, get the Z position from the PMicroscope
        /// SDK. If it's a custom microscope, get the Z position from the custom SDK
        /// 
        /// @param update boolean, if true, the focus is updated from the microscope
        /// 
        /// @return The z position of the microscope.
        public double GetFocus(bool update)
        {
            if (Properties.Settings.Default.PMicroscope)
            {
                Point3D p;
                Microscope.pMicroscope.GetPosition3D(out p, update);
                return p.Z;
            }
            else if(Properties.Settings.Default.PycroManager)
            {
                Point3D p;
                MicroManager.GetPosition3D(out p, update);
                return p.Z;
            }
            if (Properties.Settings.Default.LibPath.Contains("MTB"))
            {
                BioImager.MicroscopeConsole.Command com = BioImager.MicroscopeConsole.RunCommand
                    (new BioImager.MicroscopeConsole.Command(BioImager.MicroscopeConsole.Command.Type.GetFocus, null));
                return com.doubles[0];
            }
            if (Properties.Settings.Default.LibPath.Contains("Prio"))
            {
                return Microscope.sdk.GetZ();
            }
            if(Automation.Properties.ContainsKey("GetFocus"))
            {
                return (double)Automation.GetProperty("GetFocus");
            }
            return z;
        }

        /// It gets the lower and upper limits of the focus axis
        /// 
        /// @return The return value is a PointD object.
        public PointD GetSWLimit()
        {
            if (Properties.Settings.Default.LibPath.Contains("MTB"))
            {
                BioImager.MicroscopeConsole.Command com = BioImager.MicroscopeConsole.RunCommand(
                    new BioImager.MicroscopeConsole.Command(BioImager.MicroscopeConsole.Command.Type.GetStageSWLimit, null));
                upperLimit = com.doubles[0];
                lowerLimit = com.doubles[1];
                return new PointD(upperLimit,lowerLimit);
            }
            return new PointD(lowerLimit, upperLimit);
        }

        /// The function takes two double values, xd and yd, and sets the upper and lower limits of the
        /// focus axis
        /// 
        /// @param xd the upper limit of the focus
        /// @param yd the lower limit of the focus
        public void SetSWLimit(double xd, double yd)
        {
            if (Properties.Settings.Default.LibPath.Contains("MTB"))
            {
                BioImager.MicroscopeConsole.RunCommand(
                   new BioImager.MicroscopeConsole.Command(BioImager.MicroscopeConsole.Command.Type.SetFocusSWLimit,
                   new double[] { xd, yd }));
            }
            upperLimit = xd;
            lowerLimit = yd;
            if (Recorder.recordMicroscope)
                Recorder.AddLine("Microscope.Focus.SetSWLimit(" + xd + "," + yd + ");");
        }
    }

    /* The Objectives class is a class that contains a list of objectives */
    public class Objectives
    {
        public List<Objective> List = new List<Objective>();
       /* Creating a list of objectives. */
        public Objectives(int count)
        {
            for (int i = 0; i < count; i++)
            {
                List.Add(new Objective(i));
            }
        }
        /* The Objective class is a class that contains all the information about the objective */
        public class Objective
        {
            public Dictionary<string, object> config = new Dictionary<string, object>();
            public int Index;
            public string Name;
            public double LocateExposure = 50;
            public int WorkingDistance = 0;
            public double AcquisitionExposure = 50;
            public string Configuration = "";
            public double MoveAmountL = 40;
            public double MoveAmountR = 10;
            public double FocusMoveAmount = 0.02;
            public double ViewWidth;
            public double ViewHeight;
            public bool IsOil;
            public bool IsFluorescence;
            public Objective(int index)
            {
                Index = index;
            }
            public Objective()
            {
            }
            public override string ToString()
            {
                if (Name == "" || Name == null)
                    return "Objective " + Index.ToString();
                else return Name;
            }
        }
        private int index;
        public int moveWait = 1000;
        
        /// It waits for a second to give time for stage movements. 
        private void MoveWait()
        {
            Thread.Sleep(moveWait);
        }
        public int Index
        {
            get
            {
                return GetPosition();
            }
            set
            {
                SetPosition(value);
            }
        }
        
        /// The function is called with an integer argument, and it sets the microscope objective to
        /// that integer
        /// 
        /// @param index the index of the objective to be set
        /// 
        /// @return The return value is a boolean.
        public void SetPosition(int index)
        {
            if ((uint)index < (uint)List.Count && !List[index].IsOil && List.Exists(objective => objective.IsOil))
            {
                int currentIndex = GetPosition();
                if (index != currentIndex && (uint)currentIndex < (uint)List.Count && List[currentIndex].IsOil)
                {
                    var result = MessageBox.Show(
                        $"Switching from oil objective '{List[currentIndex]}' to dry objective '{List[index]}'. " +
                        "Remove immersion oil and check that the sample and objective are clear before continuing.",
                        "Oil to dry objective", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
                    if (result != DialogResult.OK)
                        return;
                }
            }
            if (Recorder.recordMicroscope)
                Recorder.AddLine("Microscope.Objectives.SetObjective(" + index + ");");
            this.index = index;
            if (!Properties.Settings.Default.LibPath.Contains("MTB") && !Properties.Settings.Default.LibPath.Contains("Prio") && Function.Functions.ContainsKey("SetO" + index))
            {
                Function f = Function.Functions["SetO" + index];
                App.imager.PerformFunction(f);
                return;
            }
            else if(Properties.Settings.Default.LibPath.Contains("MTB"))
            {
                BioImager.MicroscopeConsole.RunCommand(
                    new BioImager.MicroscopeConsole.Command(BioImager.MicroscopeConsole.Command.Type.SetObjective, new double[] { index }));
                this.index = index;
            }
            else if(Properties.Settings.Default.PycroManager)
            {
                MicroManager.Objectives.SetPosition(index);
            }
        }
        
        public int GetPosition()
        {
            if (Properties.Settings.Default.LibPath.Contains("MTB"))
            {
                BioImager.MicroscopeConsole.Command com = BioImager.MicroscopeConsole.RunCommand
                    (new BioImager.MicroscopeConsole.Command(BioImager.MicroscopeConsole.Command.Type.GetObjective, null));
                return (int)com.doubles[0];
            }
            else if (Properties.Settings.Default.LibPath.Contains("Prio"))
            {
                return Microscope.sdk.GetNosePiece();
            }
            else if(Properties.Settings.Default.PycroManager)
            {
                return MicroManager.Objectives.GetPosition();
            }
            else if(!Properties.Settings.Default.PMicroscope && Automation.Properties.ContainsKey("GetO1"))
            {
                if (Function.Functions.ContainsKey("GetO7"))
                {
                    bool b;
                    //We check each objective button state to determine which objective we currently are in.
                    b = (bool)Automation.GetProperty("Get01");
                    if (b)
                        return 0;
                    b = (bool)Automation.GetProperty("Get02");
                    if (b)
                        return 1;
                    b = (bool)Automation.GetProperty("Get03");
                    if (b)
                        return 2;
                    b = (bool)Automation.GetProperty("Get04");
                    if (b)
                        return 3;
                    b = (bool)Automation.GetProperty("Get05");
                    if (b)
                        return 4;
                    b = (bool)Automation.GetProperty("Get06");
                    if (b)
                        return 5;
                    b = (bool)Automation.GetProperty("Get07");
                    if (b)
                        return 6;
                }
                else
                {
                    bool b;
                    //We check each objective button state to determine which objective we currently are in.
                    b = (bool)Automation.GetProperty("Get01");
                    if (b)
                        return 0;
                    b = (bool)Automation.GetProperty("Get02");
                    if (b)
                        return 1;
                    b = (bool)Automation.GetProperty("Get03");
                    if (b)
                        return 2;
                    b = (bool)Automation.GetProperty("Get04");
                    if (b)
                        return 3;
                    b = (bool)Automation.GetProperty("Get05");
                    if (b)
                        return 4;
                    b = (bool)Automation.GetProperty("Get06");
                    if (b)
                        return 5;
                }
            }
            return index;
        }
        public Objective GetObjective()
        {
            int p = 0;
            try
            {
                p = (short)GetPosition();
                return List[p];
            }
            catch (Exception e)
            {
                Console.WriteLine(e.ToString());
            }
            return new Objective();
        }
    }

   /* The TLShutter class is a wrapper class for the shutter object */
    public class TLShutter
    {
        public static Type tlType;
        public static object tlShutter = null;
        public static int position;
        /// If the library path contains "MTB", then invoke the get_Position method on the tlShutter
        /// object. Otherwise, return the position variable
        /// 
        /// @return The position of the shutter.
        public short GetPosition()
        {
            BioImager.MicroscopeConsole.Command com = BioImager.MicroscopeConsole.RunCommand
                    (new BioImager.MicroscopeConsole.Command(BioImager.MicroscopeConsole.Command.Type.GetTLShutter, null));
            return (short)com.doubles[0];
        }
        
       /// The function takes an integer as an argument and sets the position of the shutter to the
       /// value of the integer. 
       /// 
       /// The function is called by the following line of code:
       /// 
       /// @param p 0 or 1
        public void SetPosition(int p)
        {
            if (Recorder.recordMicroscope)
                Recorder.AddLine("Microscope.TLShutter.SetPosition(" + p + ");");
            if (Properties.Settings.Default.LibPath.Contains("MTB"))
            {
                BioImager.MicroscopeConsole.RunCommand(
                    new BioImager.MicroscopeConsole.Command(BioImager.MicroscopeConsole.Command.Type.SetTLShutter, new double[] { p }));
                position = p;
            }
            if (Properties.Settings.Default.LibPath.Contains("Prio"))
            {
                if (p == 0)
                    Microscope.sdk.shutterClose();
                else
                    Microscope.sdk.shutterOpen();
            }
        }
    }
   /* The HXPShutter class is a wrapper class for the TLShutter class */
    public class HXPShutter
    {
        public static Type tlType;
        public static object tlShutter = null;
        public static int position;
        /// If the library path contains "MTB", then invoke the get_Position method on the tlShutter
        /// object. Otherwise, return the position variable
        /// 
        /// @return The position of the shutter.
        public short GetPosition()
        {
            BioImager.MicroscopeConsole.Command com = BioImager.MicroscopeConsole.RunCommand
                    (new BioImager.MicroscopeConsole.Command(BioImager.MicroscopeConsole.Command.Type.GetHXPShutter, null));
            if (com.doubles == null)
                return 0;
            return (short)com.doubles[0];
        }

        /// The function takes an integer as an argument and sets the position of the shutter to the
        /// value of the integer. 
        /// 
        /// The function is called by the following line of code:
        /// 
        /// @param p 0 or 1
        public void SetPosition(int p)
        {
            if (Recorder.recordMicroscope)
                Recorder.AddLine("Microscope.TLShutter.SetPosition(" + p + ");");
            if (Properties.Settings.Default.LibPath.Contains("MTB"))
            {
                BioImager.MicroscopeConsole.RunCommand(
                    new BioImager.MicroscopeConsole.Command(BioImager.MicroscopeConsole.Command.Type.SetHXPShutter, new double[] { p }));
                position = p;
            }
        }
    }

    /* The RLShutter class is a wrapper class for the IMTBChanger interface */
    public class RLShutter
    {
        public static Type rlType;
        public static object rlShutter = null;
        internal static int position;
        /// If the library path contains "MTB", then return the position of the shutter, otherwise
        /// return the position of the shutter
        /// 
        /// @return The position of the shutter.
        public short GetPosition()
        {
            BioImager.MicroscopeConsole.Command com = BioImager.MicroscopeConsole.RunCommand
                    (new BioImager.MicroscopeConsole.Command(BioImager.MicroscopeConsole.Command.Type.GetRLShutter, null));
            return (short)com.doubles[0];
        }
       
        /// The function takes an integer as an argument, and if the microscope is an MTB, it sets the
        /// position of the RLShutter to the value of the integer
        /// 
        /// @param p
        public void SetPosition(int p)
        {
            if (Properties.Settings.Default.LibPath.Contains("MTB"))
            {
                BioImager.MicroscopeConsole.RunCommand(
                    new BioImager.MicroscopeConsole.Command(BioImager.MicroscopeConsole.Command.Type.SetRLShutter, new double[] { p }));
            }
            position = p;
            if (Recorder.recordMicroscope)
                Recorder.AddLine("Microscope.RLShutter.SetPosition(" + p + ");");
        }
    }

    /* The LightSource class is a wrapper class for the IMTBContinual interface. */
    public class LightSource
    {
        public enum Type
        {
            HXP,
            RL,
            TL
        }
        public double position;
        public Type type;
        string name;
        public LightSource()
        {
        }
        /// If the microscope is a MTB, then get the position of the light source.
        /// 
        /// @return The position of the light source.
        public double GetPosition()
        {
            if (Properties.Settings.Default.LibPath.Contains("MTB"))
            {
                if (type == Type.HXP)
                {
                    BioImager.MicroscopeConsole.Command com = BioImager.MicroscopeConsole.RunCommand
                        (new BioImager.MicroscopeConsole.Command(BioImager.MicroscopeConsole.Command.Type.GetHXP, null));
                    return (short)com.doubles[0];
                }
                else if(type == Type.RL)
                {
                    BioImager.MicroscopeConsole.Command com = BioImager.MicroscopeConsole.RunCommand
                        (new BioImager.MicroscopeConsole.Command(BioImager.MicroscopeConsole.Command.Type.GetRLHalogen, null));
                    return (short)com.doubles[0];
                }
                else if (type == Type.TL)
                {
                    BioImager.MicroscopeConsole.Command com = BioImager.MicroscopeConsole.RunCommand
                        (new BioImager.MicroscopeConsole.Command(BioImager.MicroscopeConsole.Command.Type.GetTLHalogen, null));
                    return (short)com.doubles[0];
                }
            }
            return position;
        }
        /// The function takes a double as an argument and then calls the SetPosition function of the
        /// light source object
        /// 
        /// @param f the position of the light source
        public void SetPosition(double f)
        {
            if (Recorder.recordMicroscope)
                Recorder.AddLine("Microscope.LightSource.SetPosition(" + f + ");");
            if (Properties.Settings.Default.LibPath.Contains("MTB"))
            {
                if (type == Type.HXP)
                {
                    BioImager.MicroscopeConsole.RunCommand(
                        new BioImager.MicroscopeConsole.Command(BioImager.MicroscopeConsole.Command.Type.SetHXP, new double[] { f }));
                }
                else if(type == Type.RL)
                {
                    BioImager.MicroscopeConsole.RunCommand(
                        new BioImager.MicroscopeConsole.Command(BioImager.MicroscopeConsole.Command.Type.SetRLHalogen, new double[] { f }));
                }
                else if (type == Type.TL)
                {
                    BioImager.MicroscopeConsole.RunCommand(
                        new BioImager.MicroscopeConsole.Command(BioImager.MicroscopeConsole.Command.Type.SetTLHalogen, new double[] { f }));
                }
            }
        }
        public override string ToString()
        {
            return name;
        }
    }
    /* The class is a wrapper for the filter wheel. It has two methods, one to get the current position
    of the filter wheel and one to set the position of the filter wheel */
    public class FilterWheel
    {
        static int position;
        public FilterWheel() { }
        public FilterWheel(object o) 
        {
        }
        /// Get the current position of the filter wheel
        /// 
        /// @return The position of the filter wheel.
        public int GetPosition()
        {
            if(Properties.Settings.Default.LibPath.Contains("MTB"))
            {
                BioImager.MicroscopeConsole.Command com = BioImager.MicroscopeConsole.RunCommand
                    (new BioImager.MicroscopeConsole.Command(BioImager.MicroscopeConsole.Command.Type.GetRLShutter, null));
                return (int)com.doubles[0];
            }
            if (Properties.Settings.Default.PMicroscope)
            {
                int pos;
                Microscope.pMicroscope.GetFilterWheelPosition(out pos);
                return pos;
            }
            return -1;
        }
        
        /// The function takes an integer as an argument and sets the filter wheel position to that
        /// integer
        /// 
        /// @param i The position to set the filter wheel to.
        public void SetPosition(int i)
        {
            if (Properties.Settings.Default.LibPath.Contains("MTB"))
            {
                BioImager.MicroscopeConsole.RunCommand(
                    new BioImager.MicroscopeConsole.Command(BioImager.MicroscopeConsole.Command.Type.SetFilterWheel, new double[] { i }));
            }
            if (Properties.Settings.Default.PMicroscope)
            {
                int pos;
                Microscope.pMicroscope.SetFilterWheelPosition(i);
                if (Recorder.recordMicroscope)
                    Recorder.AddLine("Microscope.FilterWheel.SetPosition(" + i + ");");
            }
        }
    }

    public static class Microscope
    {
        /* Defining an enum. */
        public enum Actions
        {
            StageUp,
            StageRight,
            StageDown,
            StageLeft,
            StageFieldUp,
            StageFieldRight,
            StageFieldDown,
            StageFieldLeft,
            FocusUp,
            FocusDown,
            TL,
            RL,
            TakeImage,
            TakeImageStack,
            Acquisition,
            Locate,
        }
        public static bool redraw = false;
        public static Focus Focus = null;
        public static Stage Stage = null;
        public static Objectives Objectives = null;
        public static TLShutter TLShutter = null;
        public static RLShutter RLShutter = null;
        public static HXPShutter HXPShutter = null;
        public static LightSource TLHalogen = null;
        public static LightSource RLHalogen = null;
        public static LightSource HXP = null;
        public static FilterWheel TLFilterWheel = null;
        public static FilterWheel RLFilterWheel = null;
        public static FilterWheel FilterWheel = new FilterWheel();
        public static double UpperLimit, LowerLimit, fInterVal;
        public static object CmdSetMode = null;
        public static bool initialized = false;
        public static bool ArrowKeysEnabled = true;
        public static Point3D defaultPos = new Point3D(30000, 30000, 23900);
        public static object root = null;
        public static StringBuilder dllVersion = new StringBuilder();
        public static SDK sdk;
        public static int sessionID = -1;
        public static string userRx = "";
        public static PointD viewSize;
        public static PMicroscope pMicroscope = null;
        
        public static int ImageCount = 0;
        /* A property that returns the value of the GetObjective method. */
        public static Objectives.Objective Objective
        {
            get
            {
                return Objectives.GetObjective();
            }
        }
        
        /// The function initializes the microscope and the imaging library
        /// 
        /// @return The return value is an object.
        public static void Initialize()
        {
            if (initialized)
                return;
            int err;
            if (Properties.Settings.Default.PMicroscope)
            {
                pMicroscope = new PMicroscope();
                pMicroscope.Initialize();
                bool b = pMicroscope.SetPosition(new Point3D(100, 100, 100));
                Point3D p;
                bool res = pMicroscope.GetPosition3D(out p, false);
                Objectives = new Objectives(6);
                Stage = new Stage();
                Focus = new Focus();
            }
            else
            if (Properties.Settings.Default.PycroManager)
            {
                //First we determine which MMConfig file we are using. There is currently no way of doing this programmatically. So we will ask the user.
                if (Properties.Settings.Default.MMConfig == "")
                {
                    OpenFileDialog fl = new OpenFileDialog();
                    fl.Filter = "Config Files (*.cfg)|*.cfg";
                    fl.InitialDirectory = Properties.Settings.Default.AppPath;
                    MessageBox.Show("Micro-Manager current configuration file not set please select the current configuration.");
                    fl.Title = "Set Current Config File (Shown in MicroManager GUI)";
                    if (fl.ShowDialog() != DialogResult.OK)
                        Application.Exit();
                    Properties.Settings.Default.MMConfig = fl.FileName;
                }
                MicroManager.Initialize(Properties.Settings.Default.MMConfig);
                Objectives = new Objectives(7);
                for (int i = 0; i < MicroManager.Objectives.List.Count; i++)
                {
                    var configured = MicroManager.Objectives.List[i];
                    if ((uint)configured.Index < (uint)Objectives.List.Count)
                        Objectives.List[configured.Index].Name = configured.Name;
                }
                Stage = new Stage();
                Focus = new Focus();
            }
            else if (Properties.Settings.Default.SimulateCamera &&
                !Properties.Settings.Default.LibPath.Contains("MTB") && !Properties.Settings.Default.LibPath.Contains("Prio"))
            {
                Objectives = new Objectives(7);
                Stage = new Stage();
                Focus = new Focus();
            }
            else
            if (Properties.Settings.Default.AppPath == "")
            {
                OpenFileDialog fl = new OpenFileDialog();
                MessageBox.Show("Imaging application path is not set. Please set executable location.");
                fl.Title = "Set imaging application location.";
                if (fl.ShowDialog() != DialogResult.OK)
                    Application.Exit();
                Properties.Settings.Default.AppPath = fl.FileName;
                fl.Dispose();
            }
            else
            if (Properties.Settings.Default.LibPath == "")
            {
                OpenFileDialog fl = new OpenFileDialog();
                MessageBox.Show("Imaging library path is not set. Please set imaging library.");
                fl.Title = "Set imaging library location.";
                if (fl.ShowDialog() != DialogResult.OK)
                    Application.Exit();
                Properties.Settings.Default.LibPath = fl.FileName;
                fl.Dispose();
            }
            if (Properties.Settings.Default.LibPath.Contains("MTB"))
            {
                TLFilterWheel = new FilterWheel();
                RLFilterWheel = new FilterWheel();
                Stage = new Stage();
                Focus = new Focus();
                Objectives = new Objectives(7);
                TLShutter = new TLShutter();
                RLShutter = new RLShutter();
                HXPShutter = new HXPShutter();
                TLHalogen = new LightSource();
                RLHalogen = new LightSource();
                HXP = new LightSource();
                Point3D.SetLimits(Stage.minX, Stage.maxX, Stage.minY, Stage.maxY, Focus.lowerLimit, Focus.upperLimit);
                PointD.SetLimits(Stage.minX, Stage.maxX, Stage.minY, Stage.maxY);
                //We calibrate the stage and focus, so that images are taken always with same calibration
                CalibrateXYZ(0);
            }
            else if (Properties.Settings.Default.LibPath.Contains("Prio"))
            {
                sdk = new SDK();
                /* get the version number of the dll */
                if ((err = sdk.GetVersion(dllVersion)) != Prior.PRIOR_OK)
                {
                    MessageBox.Show("Error getting Prior SDK version (" + err.ToString() + ")");
                    return;
                }

                /* SDK must be initialised before any real use
                 */
                if ((err = sdk.Initialise()) != Prior.PRIOR_OK)
                {
                    MessageBox.Show("Error initialising Prior SDK (" + err.ToString() + ")");
                    return;
                }

                /* create a session in the DLL, this gives us one controller and currently an ODS and SL160 robot loader. 
                 * Multiple connections allow control of multiple stage/loaders but is outside the brief for this demo
                 */
                if ((sessionID = sdk.OpenSession()) < 0)
                {
                    MessageBox.Show("Error (" + sessionID.ToString() + ") Creating session in SDK " + dllVersion);
                    return;
                }
                int open = 0;
                try
                {
                    for (int port = 0; port < 10; port++)
                    {
                        //specify path name or PriorSDK.log is written to working directory
                        //priorSDK.Cmd(sessionID, "dll.log.on",  ref userRx);
                        /* my controller identifies on COM1, yours will probably be different.
                         */
                        /* try to connect to the ps3 */
                        open = sdk.Cmd(sessionID, "controller.connect " + port.ToString(), ref userRx, false);
                    }
                }
                catch (Exception)
                {

                }
                
                if (open != Prior.PRIOR_OK)
                {
                    MessageBox.Show("Error (" + open.ToString() + ")  connecting to stage controller ", "",
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                err = sdk.Cmd(sessionID, "controller.stage.hostdirection.set 1 1", ref userRx);
                Objectives = new Objectives(sdk.GetNosePiecePositions());
                Stage = new Stage();
                Focus = new Focus();
            }

            RectangleD rec = GetObjectiveViewRectangle();
            viewSize = new PointD(rec.W, rec.H);
            initialized = true;
        }
        /// It checks to see if the stage and focus are calibrated on the lower limit and if not, it
        /// calibrates them
        /// 
        /// @param calibMode "OnLowerLimit"
        public static void CalibrateXYZ(int calibMode)
        {
            if (Properties.Settings.Default.LibPath.Contains("MTB"))
            {
                BioImager.MicroscopeConsole.RunCommand(
                    new BioImager.MicroscopeConsole.Command(BioImager.MicroscopeConsole.Command.Type.SetCalibration, new double[] { calibMode }));
                //We check to see if focus & stage are correctly calibrated on lower limit and perform calibration if necessary
                PointD cur = Stage.GetPosition(true);
                double z = Focus.GetFocus();
                //After calibration we return to the position before calibration.
                SetPosition(cur);
                Focus.SetFocus(z);
            }
        }

        
        /// Get the current stage position and focus position, and return a Point3D object containing
        /// the stage position and focus position
        /// 
        /// @return A Point3D object.
        public static Point3D GetPosition()
        {
            PointD p = Stage.GetPosition(false);
            double f = Focus.GetFocus();
            return new Point3D(p.X, p.Y, f);
        }

       
        /// It sets the position of the stage and focus to the values in the Point3D object
        /// 
        /// @param Point3D a class that contains 3 doubles, X, Y, and Z.
        public static void SetPosition(Point3D p)
        {
            Stage.SetPosition(p.X,p.Y);
            Focus.SetFocus(p.Z);
            Microscope.redraw = true;
        }

        /// SetPosition(PointD p) sets the position of the stage to the PointD p
       /// 
       /// @param PointD a class that contains an X and Y coordinate
        public static void SetPosition(PointD p)
        {
            Stage.SetPosition(p.X, p.Y);
            Microscope.redraw = true;
        }
        /// If the shutter is closed, open it
        public static void OpenRL()
        {
            //If shutter is closed we open it.
            if (RLShutter.GetPosition() == 0)
                RLShutter.SetPosition(1);
        }

        
       /// If the shutter is closed, open it
        public static void OpenTL()
        {
            //If shutter is closed we open it.
            if (TLShutter.GetPosition() == 0)
                TLShutter.SetPosition(1);
        }

        /// If the shutter is open, then close it
        public static void CloseRL()
        {
            //If shutter is open then we close it.
            if (RLShutter.GetPosition() == 0)
                RLShutter.SetPosition(1);
        }

        /// If the shutter is open, then we close it
        public static void CloseTL()
        {
            //If shutter is open then we close it.
            if (TLShutter.GetPosition() == 0)
                TLShutter.SetPosition(1);
        }

        /// This function sets the position of the TL shutter to the value of the variable tl
        /// 
        /// @param tl the position of the shutter
        public static void SetTL(uint tl)
        {
            TLShutter.SetPosition((short)tl);
        }

        /// Set the position of the RLShutter to the value of tr
       /// 
       /// @param tr The position of the shutter.
        public static void SetRL(uint tr)
        {
            RLShutter.SetPosition((short)tr);
        }

        /// It returns the position of the TLShutter object
        /// 
        /// @return The position of the shutter.
        public static int GetTL()
        {
            return TLShutter.GetPosition();
        }

        /// GetRL() returns the position of the RLShutter object.
        /// 
        /// @return The position of the RLShutter.
        public static int GetRL()
        {
            return RLShutter.GetPosition();
        }
        /// <summary>
        /// Gets the current position of a named shutter.
        /// </summary>
        /// <param name="shutter">Name of the shutter.</param>
        /// <returns>Position of the named shutter</returns>
        public static int GetShutterPosition(string shutter)
        {
            return MicroManager.Shutters.GetPosition(shutter);
        }
        /// <summary>
        /// Sets the current position of a named shutter.
        /// </summary>
        /// <param name="shutter">Name of the shutter.</param>
        /// <returns>Position of the named shutter</returns>
        public static void SetShutterPosition(string shutter, int state)
        {
            MicroManager.Shutters.SetPosition(shutter, state);
        }
        /// Move the stage up by a distance of d
        /// 
        /// @param d The distance to move the stage in microns.
        public static void MoveUp(double d)
        {
            Stage.MoveUp(d);
        }

        /// MoveRight(double d) moves the stage right by d
        /// 
        /// @param d The distance to move the stage in microns.
        public static void MoveRight(double d)
        {
            Stage.MoveRight(d);
        }

        /// Move the stage down by the specified amount
        /// 
        /// @param d The distance to move the stage in microns.
        public static void MoveDown(double d)
        {
            Stage.MoveDown(d);
        }

        /// Move the stage left by the specified distance
        /// 
        /// @param d The distance to move the stage in microns.
        public static void MoveLeft(double d)
        {
            Stage.MoveLeft(d);
        }
        /// Move the field up by the height of the view
        public static void MoveFieldUp()
        {
            Stage.MoveUp(viewSize.Y);
        }
        /// Move the field right by the width of the view
        public static void MoveFieldRight()
        {
            Stage.MoveRight(viewSize.X);
        }
        /// Move the field down by one unit
        public static void MoveFieldDown()
        {
            Stage.MoveDown(viewSize.Y);
        }
       /// Move the field left by the width of the viewport
        public static void MoveFieldLeft()
        {
            Stage.MoveLeft(viewSize.X);
        }
        /// > The function `SetFocus` is a static function that takes a double as a parameter and calls the
        /// static function `SetFocus` on the class `Focus` with the parameter `d`
        /// 
        /// @param d The double value to set the focus to.
        public static void SetFocus(double d)
        {
            Focus.SetFocus(d);
        }
       /// It returns the current focus of the z-axis.
       /// 
       /// @return The focus of the z-axis.
        public static double GetFocus()
        {
            return Focus.GetFocus();
        }
        /// <summary>Returns the imaging folder, prompting when no destination is configured.</summary>
        public static string? GetFolder()
        {
            string directory = Properties.Settings.Default.ImagingPath;
            if (!string.IsNullOrWhiteSpace(directory))
                return directory;

            string? recorded = Recordings.GetProperty(Automation.Action.ValueType.ValuePattern, "GetFolder") as string;
            if (!string.IsNullOrWhiteSpace(recorded))
                return recorded;

            string? selected = ChooseImagingFolder();
            if (selected != null)
                RememberImagingFolder(selected);
            return selected;
        }

        internal static string? ChooseImagingFolder(IWin32Window? owner = null)
        {
            using var dialog = new FolderBrowserDialog
            {
                Description = "Select Imaging Folder",
                InitialDirectory = Properties.Settings.Default.ImagingPath
            };
            return dialog.ShowDialog(owner) == DialogResult.OK ? dialog.SelectedPath : null;
        }

        internal static void RememberImagingFolder(string? directory)
        {
            string path = string.IsNullOrWhiteSpace(directory) ? string.Empty : Path.GetFullPath(directory);
            var settings = Properties.Settings.Default;
            if (settings.ImagingPath == path)
                return;
            settings.ImagingPath = path;
            settings.Save();
        }

        /// <summary>Configures the imaging destination and creates the folder if needed.</summary>
        public static void SetFolder(string fol)
        {
            string directory = Directory.CreateDirectory(fol).FullName;
            if (Automation.Properties.ContainsKey("SetFolder"))
                Automation.SetProperty("SetFolder", fol);
            RememberImagingFolder(directory);
        }

        private static int cameraAcquisitionInProgress;
        private static CameraCapturePreview? capturePreview;

        internal static bool HasDirectCamera => Properties.Settings.Default.PMicroscope
            || Properties.Settings.Default.SimulateCamera || Properties.Settings.Default.PycroManager;
        internal static bool IsCameraAcquiring => Volatile.Read(ref cameraAcquisitionInProgress) != 0;
        internal static CameraCapturePreview? CapturePreview => Volatile.Read(ref capturePreview);
        private static double simulatedCameraExposureMilliseconds = 50;
        private static readonly object simulatedCameraSourceSync = new();

        internal static BioImage? LiveSimulatedSlide
        {
            get
            {
                var settings = Properties.Settings.Default;
                if (!settings.SimulateCamera || settings.PMicroscope)
                    return null;

                var source = Volatile.Read(ref MicroscopeSetup.simImage);
                return source != null && SimulatedSlideCamera.IsSlide(source) ? source : null;
            }
        }

        internal static Bitmap? ReadSimulatedSlidePreview(BioImage source, RectangleD field)
        {
            lock (simulatedCameraSourceSync)
            {
                if (IsCameraAcquiring || !ReferenceEquals(source, LiveSimulatedSlide))
                    return null;

                return SimulatedSlideCamera.Capture(source, "Live Camera Preview", field, preview: true);
            }
        }

        internal static BruTile.ITileSchema? GetSimulatedSlideSchema(BioImage source)
        {
            lock (simulatedCameraSourceSync)
                return ReferenceEquals(source, LiveSimulatedSlide) ? SimulatedSlideCamera.CreateNativeTileSchema(source) : null;
        }

        internal static byte[]? ReadSimulatedSlideTile(BioImage source, int level, int x, int y, int width, int height)
        {
            lock (simulatedCameraSourceSync)
            {
                if (!ReferenceEquals(source, LiveSimulatedSlide) || source.openSlideImage is not { } native)
                    return null;

                double downsample = native.GetLevelDownsample(level);
                return native.ReadRegion(level, (long)Math.Round(x * downsample), (long)Math.Round(y * downsample), width, height);
            }
        }

        internal static CameraFrameSize? ReadCameraFrameSize()
        {
            if (IsCameraAcquiring)
                return null;
            try
            {
                if (Properties.Settings.Default.PMicroscope)
                {
                    if (pMicroscope == null || !Enum.TryParse(Properties.Settings.Default.PCameraFormat, out PixelFormat format)
                        || !pMicroscope.GetSize(out int width, out int height))
                        return null;
                    return new CameraFrameSize(width, height, CameraPixelLayout.For(format).OutputBytesPerPixel);
                }

                if (Properties.Settings.Default.SimulateCamera)
                {
                    var source = TabsView.StageCaptureViewer?.SavedStageBackground?.Image ?? MicroscopeSetup.simImage;
                    if (source != null && SimulatedSlideCamera.IsSlide(source) && source.Resolutions.Count > 0)
                        return SimulatedSlideCamera.FrameSize;
                    if (source == null || source.Buffers.Count == 0 || source.SizeC <= 0)
                        return null;
                    var first = source.Buffers[0];
                    return new CameraFrameSize(first.Width, first.Height,
                        checked(CameraPixelLayout.For(first.PixelFormat).OutputBytesPerPixel * source.SizeC));
                }

                if (Properties.Settings.Default.PycroManager)
                {
                    var core = MicroManager.core;
                    int width = checked((int)core.getImageWidth());
                    int height = checked((int)core.getImageHeight());
                    int channels = checked((int)core.getNumberOfCameraChannels());
                    int bytes = checked((int)core.getBytesPerPixel());
                    int packedBytes = (core.getNumberOfComponents(), bytes) switch
                    {
                        (1, 1 or 2) or (3, 3 or 6) => bytes,
                        (3 or 4, 4) => 3,
                        (3 or 4, 8) => 6,
                        _ => 0
                    };
                    if (width > 0 && height > 0 && channels > 0 && packedBytes > 0)
                        return new CameraFrameSize(width, height, checked(packedBytes * channels));
                }
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"Could not estimate the camera frame size: {ex.Message}");
            }
            return null;
        }

        public static double GetCameraExposureMilliseconds()
        {
            if (Properties.Settings.Default.PMicroscope)
                return pMicroscope.GetExposureSeconds() * 1000;
            if (Properties.Settings.Default.SimulateCamera)
                return Volatile.Read(ref simulatedCameraExposureMilliseconds);
            if (Properties.Settings.Default.PycroManager)
                return MicroManager.core.getExposure();
            throw new NotSupportedException("Set exposure in the connected microscope application.");
        }

        internal static double? TryReadCameraExposureMilliseconds()
        {
            if (!HasDirectCamera || !TryBeginCameraOperation())
                return null;

            try
            {
                double milliseconds = GetCameraExposureMilliseconds();
                return milliseconds is > 0 and < double.PositiveInfinity ? milliseconds : null;
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"Could not read the current camera exposure: {ex.Message}");
                return null;
            }
            finally
            {
                Volatile.Write(ref cameraAcquisitionInProgress, 0);
            }
        }

        public static double SetCameraExposureMilliseconds(double milliseconds)
        {
            ValidateCameraExposureMilliseconds(milliseconds);
            BeginCameraAcquisition();
            try
            {
                return ApplyCameraExposureMilliseconds(milliseconds);
            }
            finally
            {
                Volatile.Write(ref cameraAcquisitionInProgress, 0);
            }
        }

        private static void ValidateCameraExposureMilliseconds(double milliseconds)
        {
            if (!double.IsFinite(milliseconds) || milliseconds <= 0)
                throw new ArgumentOutOfRangeException(nameof(milliseconds), "Enter a positive camera exposure.");
        }

        // The caller holds the camera acquisition lock.
        private static double ApplyCameraExposureMilliseconds(double milliseconds)
        {
            if (Properties.Settings.Default.PMicroscope)
                return pMicroscope.SetExposureSeconds(milliseconds / 1000) * 1000;
            if (Properties.Settings.Default.SimulateCamera)
                Volatile.Write(ref simulatedCameraExposureMilliseconds, milliseconds);
            else if (Properties.Settings.Default.PycroManager)
                MicroManager.core.setExposure(milliseconds);
            return GetCameraExposureMilliseconds();
        }

        private static void ApplyAcquisitionExposureMilliseconds(double requested, Action<double, double>? exposureApplied)
        {
            double applied = ApplyCameraExposureMilliseconds(requested);
            exposureApplied?.Invoke(requested, applied);
        }

        public static BioImage TakeImage()
        {
            return TakeImage(true, true, false);
        }

        public static BioImage TakeImage(bool save, bool addToImages, bool newTab)
        {
            return TakeImage(save, addToImages, null, false, newTab: newTab);
        }

        internal static BioImage TakeImage(bool save, bool addToImages, string? outputDirectory, bool pyramidal,
            int? levelCount = null, string? filenamePrefix = null, bool newTab = false)
        {
            if (!HasDirectCamera)
            {
                if (Function.Functions.TryGetValue("TakeImage", out var function))
                    App.imager.PerformFunction(function);
                else
                    MessageBox.Show("Configure the TakeImage function in Microscope Setup or select a direct camera.",
                        "Take Image", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return null;
            }

            BeginCameraAcquisition();
            try
            {
                string? output = save ? GetAcquisitionPath(outputDirectory, filenamePrefix: filenamePrefix) : null;
                if (save && output == null)
                    return null;

                var image = CaptureCameraFrame(output ?? Path.GetRandomFileName() + ".ome.tif");
                try
                {
                    if (output != null)
                        CameraTiff.Save(image, output, pyramidal, levelCount);
                }
                catch
                {
                    image.Dispose();
                    throw;
                }
                if (addToImages)
                    ShowAcquisition(image, newTab);
                return image;
            }
            finally
            {
                Volatile.Write(ref cameraAcquisitionInProgress, 0);
            }
        }

        private static void BeginCameraAcquisition(bool preview = false)
        {
            var display = preview && App.tabsView != null ? new CameraCapturePreview() : null;
            if (!TryBeginCameraOperation())
                throw new InvalidOperationException("The camera is already acquiring an image.");
            if (display != null)
                Volatile.Write(ref capturePreview, display);
        }

        private static void EndPreviewAcquisition()
        {
            Volatile.Write(ref capturePreview, null);
            Volatile.Write(ref cameraAcquisitionInProgress, 0);
        }

        private static void ReportCapturedFrame(BioImage frame, bool keepFields = false)
        {
            try
            {
                CapturePreview?.Add(frame, keepFields);
            }
            catch (Exception error)
            {
                System.Diagnostics.Trace.WriteLine($"Could not display the captured frame: {error.Message}");
            }
        }

        private static bool TryBeginCameraOperation() =>
            Interlocked.CompareExchange(ref cameraAcquisitionInProgress, 1, 0) == 0;

        internal static void SetSimulatedCameraImage(BioImage source)
        {
            BeginCameraAcquisition();
            try
            {
                lock (simulatedCameraSourceSync)
                {
                    var previous = MicroscopeSetup.simImage;
                    if (ReferenceEquals(previous, source))
                        return;
                    Volatile.Write(ref MicroscopeSetup.simImage, source);
                    try
                    {
                        previous?.openSlideImage?.Dispose();
                        previous?.Dispose();
                    }
                    catch (Exception error)
                    {
                        Trace.WriteLine($"Could not close the previous simulated camera image: {error.Message}");
                    }
                }
            }
            finally
            {
                Volatile.Write(ref cameraAcquisitionInProgress, 0);
            }
        }

        internal static bool IsValidAcquisitionPrefix(string prefix) => prefix.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

        private static string? GetAcquisitionPath(string? outputDirectory, string extension = ".ome.tif", string? filenamePrefix = null)
        {
            string? directory = string.IsNullOrWhiteSpace(outputDirectory) ? GetFolder() : outputDirectory;
            if (string.IsNullOrWhiteSpace(directory))
                return null;

            string prefix = filenamePrefix ?? Properties.Settings.Default.ImageName;
            if (!IsValidAcquisitionPrefix(prefix))
                throw new InvalidOperationException("The image name contains characters that cannot be used in a filename.");

            directory = Path.GetFullPath(directory);
            Directory.CreateDirectory(directory);
            string path;
            do
            {
                int sequence = Interlocked.Increment(ref ImageCount) - 1;
                path = Path.Combine(directory, prefix + sequence + extension);
            } while (File.Exists(path) || Directory.Exists(path));
            return path;
        }

        public static Task<string?> TakeImageZarrAsync(string? outputDirectory = null, bool pyramidal = false,
            CancellationToken cancellationToken = default, int? levelCount = null, string? filenamePrefix = null)
        {
            return CaptureZarrAsync(outputDirectory, pyramidal, cancellationToken,
                levelCount: levelCount, filenamePrefix: filenamePrefix);
        }

        internal static string? TakeImageZarrSynchronously(string? outputDirectory = null, bool pyramidal = false) =>
            CaptureZarrAsync(outputDirectory, pyramidal, CancellationToken.None, synchronousCapture: true).GetAwaiter().GetResult();

        internal static RectangleD? GetSimulatedPyramidScanBounds(PointD? origin = null)
        {
            if (!Properties.Settings.Default.SimulateCamera || Properties.Settings.Default.PMicroscope)
                return null;

            RectangleD bounds;
            if (TabsView.StageCaptureViewer?.SavedStageBackground is { } background)
                bounds = background.Bounds;
            else if (LiveSimulatedSlide is { Resolutions.Count: > 0 } slide)
            {
                PointD size = SimulatedSlideCamera.SlideSize(slide);
                bounds = new RectangleD(0, 0, size.X, size.Y);
            }
            else return null;

            PointD start = origin ?? ReadScanStagePosition();
            return new RectangleD(start.X, start.Y,
                start.X >= bounds.X && start.X < bounds.X + bounds.W ? bounds.X + bounds.W - start.X : 0,
                start.Y >= bounds.Y && start.Y < bounds.Y + bounds.H ? bounds.Y + bounds.H - start.Y : 0);
        }

        internal static IReadOnlyList<Objectives.Objective> GetObjectivePyramidObjectives()
        {
            var selectableSlots = Properties.Settings.Default.PycroManager
                ? MicroManager.Objectives.List.Select(objective => objective.Index).ToHashSet()
                : null;
            var objectives = Objectives?.List
                .Where(objective => double.IsFinite(objective.ViewWidth) && objective.ViewWidth > 0 &&
                    double.IsFinite(objective.ViewHeight) && objective.ViewHeight > 0 &&
                    (selectableSlots == null || selectableSlots.Contains(objective.Index)))
                .OrderByDescending(objective => objective.ViewWidth * objective.ViewHeight)
                .ThenBy(objective => objective.Index)
                .ToArray() ?? [];
            var eligible = new List<Objectives.Objective>();
            double previousWidth = double.PositiveInfinity, previousHeight = double.PositiveInfinity;
            foreach (var objective in objectives)
            {
                if (objective.ViewWidth >= previousWidth || objective.ViewHeight >= previousHeight)
                    continue;
                eligible.Add(objective);
                previousWidth = objective.ViewWidth;
                previousHeight = objective.ViewHeight;
            }
            return eligible;
        }

        internal static CameraObjectivePyramidLevel[] GetObjectivePyramidPlan(
            IEnumerable<Objectives.Objective> objectives, PointD size)
        {
            if (!double.IsFinite(size.X) || size.X <= 0 || !double.IsFinite(size.Y) || size.Y <= 0)
                throw new ArgumentOutOfRangeException(nameof(size), "Enter a positive scan width and height.");

            return objectives.Select(objective =>
            {
                var field = new PointD(objective.ViewWidth, objective.ViewHeight);
                var grid = new CameraScanGrid(CameraScanGrid.CountAcross(size.X, field.X),
                    CameraScanGrid.CountAcross(size.Y, field.Y)) { PhysicalSize = size };
                return new CameraObjectivePyramidLevel(objective.Index, objective.ToString(), field, grid);
            }).ToArray();
        }

        internal static async Task<string?> TakeObjectivePyramidAsync(string? outputDirectory, string filenamePrefix,
            bool saveAsZarr, IReadOnlyList<CameraObjectivePyramidLevel> selected, IProgress<int>? progress, CancellationToken cancellationToken,
            IProgress<(string Message, long Completed, long? Total)>? finalizationProgress = null, PointD? scanOrigin = null)
        {
            if (!HasDirectCamera)
                throw new NotSupportedException("A direct camera is required for an objective pyramid.");
            if (selected.Count < 2)
                throw new ArgumentException("Choose at least two calibrated objectives with decreasing fields of view.", nameof(selected));
            var camera = ReadCameraFrameSize() ?? throw new InvalidOperationException("Camera dimensions are unavailable.");

            BeginCameraAcquisition(preview: true);
            string? scratch = null;
            bool complete = false;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                PointD origin = scanOrigin ?? ReadScanStagePosition();
                if (GetSimulatedPyramidScanBounds(origin) is { } bounds && selected.Any(level =>
                    level.Grid.PhysicalSize is not { } size || size.X > bounds.W || size.Y > bounds.H))
                    throw new InvalidOperationException("The planned scan extends past the simulated slide. Reopen Take Pyramidal Image to update the scan area.");
                foreach (var level in selected)
                    ValidateScanBounds(level.Grid, origin, level.FieldSize);

                string? output = GetAcquisitionPath(outputDirectory, saveAsZarr ? ".ome.zarr" : ".ome.tif", filenamePrefix);
                if (output == null)
                    return null;
                scratch = Path.Combine(Path.GetDirectoryName(output)!, $".bioimager-objective-pyramid-{Guid.NewGuid():N}");
                Directory.CreateDirectory(scratch);

                var acquired = new List<CameraSeriesPreview>();
                int capturedTiles = 0;
                for (int levelIndex = 0; levelIndex < selected.Count; levelIndex++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var level = selected[levelIndex];
                    finalizationProgress?.Report(($"Preparing level {levelIndex + 1:N0}/{selected.Count:N0} · {level.Name}", 0, null));
                    SelectScanObjective(level.ObjectiveIndex);
                    MoveScanStage(origin);
                    VerifyScanPosition(origin, level.FieldSize, 0, 0);
                    bool finest = levelIndex == selected.Count - 1;
                    string path = finest && saveAsZarr ? output : Path.Combine(scratch, $"level-{levelIndex}.ome.zarr");
                    var mosaic = CreateMosaicPlan(level.Grid, origin, level.FieldSize, level.ObjectiveIndex, null, finest);
                    CameraZarr.NativePyramidCopy? pyramid = null;
                    if (finest)
                    {
                        var baseSize = level.GetRasterSize(camera);
                        double baseX = level.FieldSize.X / camera.Width, baseY = level.FieldSize.Y / camera.Height;
                        var resolutions = new CameraPyramidResolution[selected.Count];
                        resolutions[0] = new(new System.Drawing.Size(baseSize.Width, baseSize.Height), 1, 1)
                        { StoredPixelSizeMicrometers = (baseX, baseY) };
                        for (int reduced = 1; reduced < resolutions.Length; reduced++)
                        {
                            var source = acquired[acquired.Count - reduced];
                            var pixel = source.PixelSizeMicrometers;
                            resolutions[reduced] = new(source.ImageSize, pixel.X / baseX, pixel.Y / baseY)
                            { StoredPixelSizeMicrometers = (pixel.X, pixel.Y) };
                        }
                        pyramid = CameraZarr.NativePyramidCopy.FromAcquiredObjectives(acquired.ToArray(), resolutions);
                    }
                    int offset = capturedTiles;
                    IProgress<int>? levelProgress = progress == null ? null
                        : new CameraWriteProgress.Reporter<int>(count => progress.Report(offset + count));
                    var saved = await SaveTileScanAsync(path, mosaic, zarr: true, levelProgress, cancellationToken,
                        finalizationProgress: null, stopAndSaveToken: CancellationToken.None, acquiredPyramid: pyramid,
                        zarrFinalizationProgress: finalizationProgress);
                    if (saved == null || saved.Value.CapturedTiles != level.Grid.TileCount)
                        throw new IOException($"Objective {level.Name} did not capture every field.");
                    capturedTiles += saved.Value.CapturedTiles;
                    if (!finest)
                        acquired.Add(await CameraSeriesPreview.OpenAsync(path));
                    else if (!saveAsZarr)
                    {
                        var preview = await CameraSeriesPreview.OpenAsync(path);
                        await preview.ExportAsync(output, finalizationProgress, cancellationToken, preservePyramid: true);
                    }
                }
                complete = true;
                return output;
            }
            catch (Exception error) when (scratch != null && !cancellationToken.IsCancellationRequested &&
                error is not CameraSlideScanInterruptedException)
            {
                if (Directory.Exists(scratch) && !Directory.EnumerateFileSystemEntries(scratch).Any())
                {
                    Directory.Delete(scratch);
                    scratch = null;
                    throw new IOException($"Objective pyramid capture failed before any level was saved. {error.Message}", error);
                }
                throw new IOException($"Objective pyramid capture failed. Acquired levels were kept at {scratch}. {error.Message}", error);
            }
            finally
            {
                EndPreviewAcquisition();
                if (scratch != null && (complete || cancellationToken.IsCancellationRequested) && Directory.Exists(scratch))
                    Directory.Delete(scratch, recursive: true);
            }
        }

        /// <exception cref="CameraStackInterruptedException">The capture was interrupted and its completed slices were saved.</exception>
        public static async Task<string?> TakeImageStackZarrAsync(double upperLimit, double lowerLimit, double interval,
            string? outputDirectory = null, bool pyramidal = false, IProgress<int>? progress = null,
            CancellationToken cancellationToken = default) =>
            (await TakeImageStackAsync(upperLimit, lowerLimit, interval, CancellationToken.None,
                true, outputDirectory, pyramidal, progress, cancellationToken))?.Path;

        /// <exception cref="CameraStackInterruptedException">The capture was interrupted and its completed slices were saved.</exception>
        public static async Task<(string Path, long UncompressedBytes)?> TakeImageStackTiffAsync(
            double upperLimit, double lowerLimit, double interval, string? outputDirectory = null,
            bool pyramidal = false, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
        {
            var saved = await TakeImageStackAsync(upperLimit, lowerLimit, interval, CancellationToken.None,
                false, outputDirectory, pyramidal, progress, cancellationToken);
            return saved is { } stack ? (stack.Path, stack.UncompressedBytes) : null;
        }

        /// <summary>Streams a Z-stack to OME-TIFF or OME-Zarr.</summary>
        /// <remarks>A stop request saves the captured slices. Cancellation discards the acquisition while it is being written.</remarks>
        /// <exception cref="CameraStackInterruptedException">The capture was interrupted and its completed slices were saved.</exception>
        /// <exception cref="CameraStackSaveException">Saving failed and the completed slices remain available for recovery.</exception>
        public static Task<(string Path, long UncompressedBytes, int CapturedSlices)?> TakeImageStackAsync(
            double upperLimit, double lowerLimit, double interval, CancellationToken stopAndSaveToken,
            bool omeZarr = false, string? outputDirectory = null, bool pyramidal = false,
            IProgress<int>? progress = null, CancellationToken cancellationToken = default) =>
            TakeImageStackAsync(upperLimit, lowerLimit, interval, stopAndSaveToken, omeZarr, outputDirectory,
                pyramidal, progress, cancellationToken, null);

        internal static Task<(string Path, long UncompressedBytes, int CapturedSlices)?> TakeImageStackAsync(
            double upperLimit, double lowerLimit, double interval, CancellationToken stopAndSaveToken,
            bool omeZarr, string? outputDirectory, bool pyramidal, IProgress<int>? progress,
            CancellationToken cancellationToken, IProgress<(string Message, long Completed, long? Total)>? finalizationProgress,
            double? exposureMilliseconds = null, string? filenamePrefix = null, Action<double, double>? exposureApplied = null) =>
            CaptureZStackAsync(upperLimit, lowerLimit, interval, stopAndSaveToken, omeZarr, outputDirectory, pyramidal,
                progress, cancellationToken, finalizationProgress, exposureMilliseconds, filenamePrefix, exposureApplied);

        private static async Task<(string Path, long UncompressedBytes, int CapturedSlices)?> CaptureZStackAsync(
            double upperLimit, double lowerLimit, double interval, CancellationToken stopAndSaveToken,
            bool omeZarr, string? outputDirectory, bool pyramidal, IProgress<int>? progress,
            CancellationToken cancellationToken, IProgress<(string Message, long Completed, long? Total)>? finalizationProgress,
            double? exposureMilliseconds = null, string? filenamePrefix = null, Action<double, double>? exposureApplied = null,
            bool synchronousCapture = false)
        {
            if (!HasDirectCamera)
                throw new NotSupportedException("Capturing a stack requires Python Microscope, Micro-Manager or a simulated camera.");
            int planeCount = GetStackPlaneCount(upperLimit, lowerLimit, interval);
            if (exposureMilliseconds is double requestedExposure)
                ValidateCameraExposureMilliseconds(requestedExposure);
            BeginCameraAcquisition(preview: !synchronousCapture);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (stopAndSaveToken.IsCancellationRequested)
                    return null;
                string? output = GetAcquisitionPath(outputDirectory, omeZarr ? ".ome.zarr" : ".ome.tif", filenamePrefix);
                if (output == null)
                    return null;

                string frameName = Path.GetRandomFileName() + ".ome.tif";
                CameraFrameLayout? frameLayout = null;
                var elapsed = new Stopwatch();
                (Exception Error, double? RequestedFocus)? interruption = null;

                async ValueTask<BioImage?> Capture(int z)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (stopAndSaveToken.IsCancellationRequested)
                        return null;
                    if (z == 0 && exposureMilliseconds is double acquisitionExposure)
                        ApplyAcquisitionExposureMilliseconds(acquisitionExposure, exposureApplied);
                    double? requestedFocus = Math.Max(lowerLimit, upperLimit - z * interval);
                    BioImage? frame = null;
                    try
                    {
                        MoveCaptureFocus(requestedFocus.Value, z == 0);
                        requestedFocus = null;
                        cancellationToken.ThrowIfCancellationRequested();
                        if (stopAndSaveToken.IsCancellationRequested)
                            return null;
                        TimeSpan captureStart = elapsed.Elapsed;
                        if (z == 0)
                            elapsed.Start();
                        frame = await CaptureCameraFrameAsync(frameName, cancellationToken, captureStart.TotalSeconds,
                            synchronousCapture);
                        var current = CameraFrameLayout.Read(frame);
                        frameLayout?.ValidateNext(current);
                        frameLayout ??= current;
                        ReportCapturedFrame(frame);
                        return frame;
                    }
                    catch (Exception ex)
                    {
                        frame?.Dispose();
                        if (ex is OperationCanceledException or OutOfMemoryException)
                            throw;
                        interruption = (ex, requestedFocus);
                        return null;
                    }
                }

                var series = new CameraSeries(planeCount, 1, interval, TimeSpan.Zero, exposureMilliseconds);
                var (bytes, capturedSlices) = await SaveCameraSeriesAsync(output, series, omeZarr, pyramidal, Capture, progress,
                    cancellationToken, finalizationProgress, synchronousCapture).ConfigureAwait(false);
                if (interruption is { } failure)
                {
                    if (capturedSlices == 0)
                        ExceptionDispatchInfo.Throw(failure.Error);
                    throw new CameraStackInterruptedException(output, bytes, capturedSlices, planeCount,
                        failure.Error, failure.RequestedFocus);
                }
                return capturedSlices == 0 ? null : (output, bytes, capturedSlices);
            }
            finally
            {
                EndPreviewAcquisition();
            }
        }

        public static Task<(string Path, long UncompressedBytes)?> TakeTimeLapseAsync(int timepoints,
            TimeSpan interval, bool omeZarr = false, string? outputDirectory = null, bool pyramidal = false,
            (double UpperLimit, double LowerLimit, double Step)? zStack = null, IProgress<int>? progress = null,
            CancellationToken cancellationToken = default) =>
            TakeTimeLapseAsync(timepoints, interval, CancellationToken.None, omeZarr, outputDirectory, pyramidal,
                zStack, progress, cancellationToken);

        /// <summary>Streams a time-lapse to OME-TIFF or OME-Zarr.</summary>
        /// <remarks>
        /// Requesting a stop saves the complete time points, including a Z-stack already in progress.
        /// Cancellation discards the acquisition while the output is still being written.
        /// </remarks>
        /// <exception cref="CameraTimeLapseInterruptedException">A camera read or focus move failed with saved time points or recoverable slices.</exception>
        /// <exception cref="CameraTimeLapseSaveException">Saving failed and completed time points or slices remain available for recovery.</exception>
        public static async Task<(string Path, long UncompressedBytes)?> TakeTimeLapseAsync(int timepoints,
            TimeSpan interval, CancellationToken stopAndSaveToken, bool omeZarr = false, string? outputDirectory = null,
            bool pyramidal = false, (double UpperLimit, double LowerLimit, double Step)? zStack = null,
            IProgress<int>? progress = null, CancellationToken cancellationToken = default)
        {
            var saved = await TakeTimeLapseAsync(timepoints, interval, stopAndSaveToken, omeZarr, outputDirectory,
                pyramidal, zStack, progress, cancellationToken, null);
            return saved is { } result ? (result.Path, result.UncompressedBytes) : null;
        }

        internal static async Task<(string Path, long UncompressedBytes, int CapturedTimePoints)?> TakeTimeLapseAsync(int timepoints,
            TimeSpan interval, CancellationToken stopAndSaveToken, bool omeZarr, string? outputDirectory,
            bool pyramidal, (double UpperLimit, double LowerLimit, double Step)? zStack, IProgress<int>? progress,
            CancellationToken cancellationToken, IProgress<(string Message, long Completed, long? Total)>? finalizationProgress,
            IProgress<(int Timepoint, TimeSpan Remaining)>? waitProgress = null, double? exposureMilliseconds = null,
            string? filenamePrefix = null, Action<double, double>? exposureApplied = null)
        {
            if (!HasDirectCamera)
                throw new NotSupportedException("Time-lapse capture requires Python Microscope, Micro-Manager or a simulated camera.");
            ArgumentOutOfRangeException.ThrowIfLessThan(timepoints, 2);
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
            if (exposureMilliseconds is double requestedExposure)
                ValidateCameraExposureMilliseconds(requestedExposure);
            int planes = zStack is { } bounds ? GetStackPlaneCount(bounds.UpperLimit, bounds.LowerLimit, bounds.Step) : 1;
            var series = new CameraSeries(planes, timepoints, zStack?.Step ?? 0, interval, exposureMilliseconds);

            BeginCameraAcquisition(preview: true);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (stopAndSaveToken.IsCancellationRequested)
                    return null;
                string? output = GetAcquisitionPath(outputDirectory, omeZarr ? ".ome.zarr" : ".ome.tif", filenamePrefix);
                if (output == null)
                    return null;

                string frameName = Path.GetRandomFileName() + ".ome.tif";
                var elapsed = new Stopwatch();
                TimeSpan previousTimepoint = TimeSpan.Zero;
                CameraFrameLayout? frameLayout = null;
                (Exception Error, int Z, int T, double? RequestedFocus)? interruption = null;
                // A stop request wakes the interval delay. The current time point and the file writers still use the discard token.
                using var wake = stopAndSaveToken.CanBeCanceled
                    ? CancellationTokenSource.CreateLinkedTokenSource(stopAndSaveToken, cancellationToken) : null;
                async ValueTask<BioImage?> Capture(int index)
                {
                    var (z, t) = series.GetCoordinates(index);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (z == 0 && stopAndSaveToken.IsCancellationRequested)
                        return null;
                    if (index == 0 && exposureMilliseconds is double acquisitionExposure)
                        ApplyAcquisitionExposureMilliseconds(acquisitionExposure, exposureApplied);
                    if (zStack is { } range)
                    {
                        double focus = Math.Max(range.LowerLimit, range.UpperLimit - z * range.Step);
                        try
                        {
                            MoveCaptureFocus(focus, index == 0);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                        {
                            interruption = (ex, z, t, focus);
                            return null;
                        }
                    }
                    if (z == 0 && t > 0)
                    {
                        TimeSpan remaining = interval - (elapsed.Elapsed - previousTimepoint);
                        bool showCountdown = waitProgress != null && remaining >= TimeSpan.FromSeconds(1);
                        double maximumDelayMilliseconds = showCountdown ? 1000 : 3_600_000;
                        try
                        {
                            while (remaining > TimeSpan.Zero)
                            {
                                if (showCountdown)
                                {
                                    waitProgress!.Report((t + 1, remaining));
                                    remaining = interval - (elapsed.Elapsed - previousTimepoint);
                                    if (remaining <= TimeSpan.Zero)
                                        break;
                                }
                                await Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp(remaining.TotalMilliseconds, 1,
                                    maximumDelayMilliseconds)),
                                    wake?.Token ?? cancellationToken);
                                remaining = interval - (elapsed.Elapsed - previousTimepoint);
                            }
                        }
                        catch (OperationCanceledException) when (stopAndSaveToken.IsCancellationRequested
                            && !cancellationToken.IsCancellationRequested)
                        {
                            return null;
                        }
                        cancellationToken.ThrowIfCancellationRequested();
                        if (stopAndSaveToken.IsCancellationRequested)
                            return null;
                        if (showCountdown)
                        {
                            waitProgress!.Report((t + 1, TimeSpan.Zero));
                            await Task.Yield();
                        }
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    if (z == 0 && stopAndSaveToken.IsCancellationRequested)
                        return null;
                    TimeSpan captureStart = elapsed.Elapsed;
                    if (index == 0)
                        elapsed.Start();
                    if (z == 0)
                        previousTimepoint = captureStart;
                    BioImage? frame = null;
                    try
                    {
                        frame = await CaptureCameraFrameAsync(frameName, cancellationToken, captureStart.TotalSeconds);
                        var current = CameraFrameLayout.Read(frame);
                        frameLayout?.ValidateNext(current);
                        frameLayout ??= current;

                        ReportCapturedFrame(frame);
                        return frame;
                    }
                    catch (Exception ex)
                    {
                        frame?.Dispose();
                        if (ex is OperationCanceledException or OutOfMemoryException)
                            throw;
                        interruption = (ex, z, t, null);
                        return null;
                    }
                }

                CameraSeriesCheckpoint.PendingCapture? pendingStack = null;
                var (bytes, capturedFrames) = await SaveCameraSeriesAsync(output, series, omeZarr, pyramidal, Capture, progress,
                    cancellationToken, finalizationProgress, pendingStackReady: stack => pendingStack = stack);
                int capturedTimePoints = series.CompletedTimepoints(capturedFrames);

                if (interruption is { } failure)
                {
                    if (capturedTimePoints == 0 && pendingStack == null)
                        ExceptionDispatchInfo.Throw(failure.Error);
                    throw new CameraTimeLapseInterruptedException(output, bytes, capturedTimePoints, failure.T + 1, failure.Z + 1,
                        failure.Error, failure.RequestedFocus, pendingStack);
                }
                return capturedTimePoints == 0 ? null : (output, bytes, capturedTimePoints);
            }
            finally
            {
                EndPreviewAcquisition();
            }
        }

        private static async Task<(long UncompressedBytes, int CapturedFrames)> SaveCameraSeriesAsync(string output, CameraSeries series, bool zarr,
            bool pyramidal, Func<int, ValueTask<BioImage?>> capture, IProgress<int>? progress, CancellationToken cancellationToken,
            IProgress<(string Message, long Completed, long? Total)>? finalizationProgress, bool synchronousCapture = false,
            Action<CameraSeriesCheckpoint.PendingCapture>? pendingStackReady = null)
        {
            if (!zarr)
                return await CameraTiff.SaveSeriesAsync(output, series, pyramidal, capture, progress, cancellationToken,
                    finalizationProgress, writeFramesOnCaller: synchronousCapture, pendingStackReady).ConfigureAwait(false);

            var saved = await CameraZarr.SaveSeriesAsync(output, series, pyramidal, capture, progress, cancellationToken,
                finalizationProgress, synchronousCapture, pendingStackReady).ConfigureAwait(false);
            if (saved == null)
                return default;
            var size = saved.Image;
            long bytes = checked((long)size.SizeX * size.SizeY * size.SizeC * size.SizeZ * size.SizeT * saved.Layout.SampleBytes);
            return (bytes, saved.CapturedCount);
        }

        private static void MoveCaptureFocus(double focus, bool firstPlane)
        {
            if (firstPlane && Properties.Settings.Default.PMicroscope)
                ReadScanStagePosition();
            if (!Focus.TrySetFocus(focus))
                throw new IOException("The microscope could not move to the requested focus.");
            if (Properties.Settings.Default.PycroManager && !Properties.Settings.Default.PMicroscope)
                MicroManager.core.waitForDevice(MicroManager.core.getFocusDevice());
        }

        public static Task<string?> TakeTilesZarrAsync(int columns, int rows, string? outputDirectory = null,
            bool pyramidal = true, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
        {
            return TakeTilesAsync(columns, rows, outputDirectory, true, pyramidal, progress, cancellationToken);
        }

        public static Task<string?> TakeTilesTiffAsync(int columns, int rows, string? outputDirectory = null,
            bool pyramidal = false, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
        {
            return TakeTilesAsync(columns, rows, outputDirectory, false, pyramidal, progress, cancellationToken);
        }

        public static Task<string?> TakeTilesTiffAsync(int columns, int rows, string? outputDirectory,
            bool pyramidal, IProgress<int>? progress, CancellationToken cancellationToken,
            IProgress<CameraTiffMosaicProgress>? finalizationProgress)
        {
            return TakeTilesAsync(columns, rows, outputDirectory, false, pyramidal, progress, cancellationToken, finalizationProgress);
        }

        private static async Task<string?> TakeTilesAsync(int columns, int rows, string? outputDirectory,
            bool zarr, bool pyramidal, IProgress<int>? progress, CancellationToken cancellationToken,
            IProgress<CameraTiffMosaicProgress>? finalizationProgress = null) =>
            (await TakeTileMosaicAsync(columns, rows, outputDirectory, zarr, pyramidal, progress, cancellationToken,
                finalizationProgress, CancellationToken.None))?.Path;

        internal static async Task<(string Path, int CapturedTiles, int PlannedTiles)?> TakeTileMosaicAsync(int columns, int rows,
            string? outputDirectory, bool zarr, bool pyramidal, IProgress<int>? progress, CancellationToken cancellationToken,
            IProgress<CameraTiffMosaicProgress>? finalizationProgress, CancellationToken stopAndSaveToken)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(columns);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rows);
            var grid = new CameraScanGrid(columns, rows);
            var fieldSize = viewSize;
            if (!HasDirectCamera)
                throw new NotSupportedException("A slide scan requires Python Microscope, Micro-Manager or a simulated camera.");
            ValidateFieldSize(fieldSize);

            BeginCameraAcquisition(preview: true);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (stopAndSaveToken.IsCancellationRequested)
                    return null;
                string? output = GetAcquisitionPath(outputDirectory, zarr ? ".ome.zarr" : ".ome.tif");
                if (output == null)
                    return null;

                PointD origin = ReadScanStagePosition();
                ValidateScanBounds(grid, origin, fieldSize);
                var plan = CreateMosaicPlan(grid, origin, fieldSize, Objectives.GetPosition(), null, pyramidal);
                return await SaveTileScanAsync(output, plan, zarr, progress, cancellationToken,
                    finalizationProgress, stopAndSaveToken);
            }
            finally
            {
                EndPreviewAcquisition();
            }
        }

        internal static (CameraScanGrid Grid, PointD FieldSize) GetSlideScanPlan(RectangleD area, int objectiveIndex)
        {
            if (!double.IsFinite(area.X) || !double.IsFinite(area.Y)
                || !double.IsFinite(area.W) || area.W <= 0 || !double.IsFinite(area.H) || area.H <= 0)
                throw new ArgumentException("Enter a valid slide origin and positive width and height.", nameof(area));

            var fieldSize = GetScanFieldSize(objectiveIndex);
            var grid = new CameraScanGrid(CameraScanGrid.CountAcross(area.W, fieldSize.X),
                CameraScanGrid.CountAcross(area.H, fieldSize.Y)) { PhysicalSize = new PointD(area.W, area.H) };
            ValidateScanBounds(grid, new PointD(area.X, area.Y), fieldSize);
            return (grid, fieldSize);
        }

        /// <exception cref="CameraSlideScanInterruptedException">A camera or stage failure interrupted the scan and the acquired fields were saved.</exception>
        public static Task TakeSlideAsync(string path, RectangleD area, int objectiveIndex, double focus,
            bool pyramidal = true, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
        {
            return TakeSlideAsync(path, area, objectiveIndex, focus, pyramidal, progress, cancellationToken, null);
        }

        /// <exception cref="CameraSlideScanInterruptedException">A camera or stage failure interrupted the scan and the acquired fields were saved.</exception>
        public static Task TakeSlideAsync(string path, RectangleD area, int objectiveIndex, double focus,
            bool pyramidal, IProgress<int>? progress, CancellationToken cancellationToken,
            IProgress<CameraTiffMosaicProgress>? finalizationProgress) => TakeSlideAsync(path, area, objectiveIndex, focus, pyramidal,
                progress, cancellationToken, finalizationProgress, CancellationToken.None);

        /// <summary>Acquires a slide mosaic and saves its captured fields when a stop is requested.</summary>
        /// <returns>The saved mosaic and field counts, or null when the scan stopped before capturing a field.</returns>
        /// <exception cref="CameraSlideScanInterruptedException">A camera or stage failure interrupted the scan and the acquired fields were saved.</exception>
        public static Task<(string Path, int CapturedTiles, int PlannedTiles)?> TakeSlideAsync(string path, RectangleD area,
            int objectiveIndex, double focus, bool pyramidal, IProgress<int>? progress, CancellationToken cancellationToken,
            IProgress<CameraTiffMosaicProgress>? finalizationProgress, CancellationToken stopAndSaveToken) =>
            TakeSlideAsync(path, area, objectiveIndex, focus, pyramidal, progress, cancellationToken, finalizationProgress,
                stopAndSaveToken, null);

        internal static async Task<(string Path, int CapturedTiles, int PlannedTiles)?> TakeSlideAsync(string path, RectangleD area,
            int objectiveIndex, double focus, bool pyramidal, IProgress<int>? progress, CancellationToken cancellationToken,
            IProgress<CameraTiffMosaicProgress>? finalizationProgress, CancellationToken stopAndSaveToken, double? exposureMilliseconds,
            Action<double, double>? exposureApplied = null)
        {
            if (!HasDirectCamera)
                throw new NotSupportedException("A slide scan requires Python Microscope, Micro-Manager or a simulated camera.");
            if (!double.IsFinite(focus))
                throw new ArgumentOutOfRangeException(nameof(focus), "Enter a valid focus position.");
            if (exposureMilliseconds is double requestedExposure)
                ValidateCameraExposureMilliseconds(requestedExposure);
            bool zarr = IsZarrMosaicPath(path);
            var (grid, fieldSize) = GetSlideScanPlan(area, objectiveIndex);
            var origin = new PointD(area.X, area.Y);
            var plan = CreateMosaicPlan(grid, origin, fieldSize, objectiveIndex, focus, pyramidal);
            string output = Path.GetFullPath(path);
            if (File.Exists(output) || Directory.Exists(output))
                throw new IOException($"The output already exists: {output}");

            BeginCameraAcquisition(preview: true);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (stopAndSaveToken.IsCancellationRequested)
                    return null;
                Directory.CreateDirectory(Path.GetDirectoryName(output)!);

                bool ShouldStop()
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return stopAndSaveToken.IsCancellationRequested;
                }

                bool PrepareFirstField()
                {
                    SelectScanObjective(objectiveIndex);
                    if (ShouldStop())
                        return false;
                    MoveScanStage(origin);
                    VerifyScanPosition(origin, fieldSize, 0, 0);
                    if (ShouldStop())
                        return false;
                    MoveCaptureFocus(focus, firstPlane: false);
                    if (exposureMilliseconds is double acquisitionExposure)
                    {
                        if (ShouldStop())
                            return false;
                        ApplyAcquisitionExposureMilliseconds(acquisitionExposure, exposureApplied);
                    }
                    return !ShouldStop();
                }

                return await SaveTileScanAsync(output, plan, zarr, progress, cancellationToken,
                    finalizationProgress, stopAndSaveToken, requestedExposureMilliseconds: exposureMilliseconds,
                    prepareFirstField: PrepareFirstField);
            }
            finally
            {
                EndPreviewAcquisition();
            }
        }

        /// <summary>Copies the acquired fields into a new mosaic and acquires the remaining fields from its saved plan.</summary>
        public static async Task<(string Path, int CapturedTiles, int PlannedTiles)?> ResumeSlideScanAsync(string partialPath,
            string path, IProgress<int>? progress = null, CancellationToken cancellationToken = default,
            IProgress<CameraTiffMosaicProgress>? finalizationProgress = null, CancellationToken stopAndSaveToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (stopAndSaveToken.IsCancellationRequested)
                return null;
            var source = await CameraSeriesPreview.OpenAsync(partialPath);
            return await ResumeSlideScanAsync(new CameraMosaicReplay(source), path, progress, cancellationToken,
                finalizationProgress, stopAndSaveToken);
        }

        internal static async Task<(string Path, int CapturedTiles, int PlannedTiles)?> ResumeSlideScanAsync(CameraMosaicReplay replay,
            string path, IProgress<int>? progress, CancellationToken cancellationToken,
            IProgress<CameraTiffMosaicProgress>? finalizationProgress, CancellationToken stopAndSaveToken, bool matchLastExposure = false,
            Action<double, double>? exposureApplied = null)
        {
            if (!HasDirectCamera)
                throw new NotSupportedException("Slide scan resume requires Python Microscope, Micro-Manager or a simulated camera.");
            double? exposureMilliseconds = matchLastExposure
                ? replay.LastFieldUniformExposureMilliseconds ?? throw new InvalidOperationException(
                    "The last saved field must have the same recorded exposure for every channel.")
                : null;
            bool zarr = IsZarrMosaicPath(path);
            string output = Path.GetFullPath(path);
            if (File.Exists(output) || Directory.Exists(output))
                throw new IOException($"Choose a new output path. The file or folder already exists: {output}");
            cancellationToken.ThrowIfCancellationRequested();
            if (stopAndSaveToken.IsCancellationRequested)
                return null;
            var plan = replay.Plan;
            if ((uint)plan.ObjectiveIndex >= Objectives.List.Count || Objectives.List[plan.ObjectiveIndex].ToString() != plan.ObjectiveName)
                throw new InvalidOperationException("The original scan objective does not match the current microscope configuration.");
            if (plan.AreaWidth.HasValue)
            {
                var fieldSize = GetScanFieldSize(plan.ObjectiveIndex);
                if (fieldSize.X != plan.FieldWidth || fieldSize.Y != plan.FieldHeight)
                    throw new InvalidOperationException("The original scan objective calibration does not match the current settings.");
            }
            ValidateScanBounds(plan.Grid, plan.Origin, plan.FieldSize);
            if (ReadCameraFrameSize() is { } camera && (camera.Width != plan.FrameWidth || camera.Height != plan.FrameHeight))
                throw new InvalidOperationException("The current camera dimensions do not match the original scan.");

            BeginCameraAcquisition(preview: true);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (stopAndSaveToken.IsCancellationRequested)
                    return null;
                Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                return await SaveTileScanAsync(output, plan, zarr, progress, cancellationToken,
                    finalizationProgress, stopAndSaveToken, replay, exposureMilliseconds, exposureApplied);
            }
            finally
            {
                EndPreviewAcquisition();
            }
        }

        private static bool IsZarrMosaicPath(string path)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            if (path.EndsWith(".ome.zarr", StringComparison.OrdinalIgnoreCase))
                return true;
            if (path.EndsWith(".ome.tif", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".ome.tiff", StringComparison.OrdinalIgnoreCase))
                return false;
            throw new ArgumentException("Choose a filename ending in .ome.tif or .ome.zarr.", nameof(path));
        }

        private static CameraMosaicPlan CreateMosaicPlan(CameraScanGrid grid, PointD origin, PointD fieldSize,
            int objectiveIndex, double? focus, bool pyramidal) => new(grid.Columns, grid.Rows, origin.X, origin.Y,
                fieldSize.X, fieldSize.Y, grid.PhysicalSize?.X, grid.PhysicalSize?.Y, objectiveIndex,
                (uint)objectiveIndex < Objectives.List.Count ? Objectives.List[objectiveIndex].ToString() : "", focus, pyramidal);

        private static void SelectScanObjective(int objectiveIndex)
        {
            MicroManager.Objectives.Objective? configured = null;
            if (Properties.Settings.Default.PycroManager)
                configured = MicroManager.Objectives.List.Find(item => item.Index == objectiveIndex)
                    ?? throw new InvalidOperationException($"No Micro-Manager objective is configured for turret slot {objectiveIndex + 1}.");
            if (Objectives.GetPosition() == objectiveIndex)
                return;
            Objectives.SetPosition(objectiveIndex);
            if (configured != null)
                MicroManager.core.waitForConfig(MicroManager.TurretName, configured.Name);
            if (Objectives.GetPosition() != objectiveIndex)
                throw new IOException("The microscope did not report the requested objective. Check the objective position.");
        }

        private static PointD GetScanFieldSize(int objectiveIndex)
        {
            if (objectiveIndex < 0 || objectiveIndex >= Objectives.List.Count)
                throw new ArgumentOutOfRangeException(nameof(objectiveIndex), "Choose a microscope objective.");
            var objective = Objectives.List[objectiveIndex];
            var fieldSize = new PointD(objective.ViewWidth, objective.ViewHeight);
            ValidateFieldSize(fieldSize);
            return fieldSize;
        }

        private static void ValidateFieldSize(PointD fieldSize)
        {
            if (!double.IsFinite(fieldSize.X) || fieldSize.X <= 0 || !double.IsFinite(fieldSize.Y) || fieldSize.Y <= 0)
                throw new InvalidOperationException("Set a positive field width and height before scanning.");
        }

        private static void ValidateScanBounds(CameraScanGrid grid, PointD origin, PointD fieldSize)
        {
            _ = grid.TileCount;
            double lastX = origin.X + (grid.Columns - 1) * fieldSize.X;
            double lastY = origin.Y + (grid.Rows - 1) * fieldSize.Y;
            if (!double.IsFinite(origin.X) || !double.IsFinite(origin.Y)
                || !double.IsFinite(lastX) || !double.IsFinite(lastY))
                throw new ArgumentOutOfRangeException(nameof(origin), "The scan extends beyond valid stage coordinates.");
            if ((Stage.minX < Stage.maxX && (origin.X < Stage.minX || lastX > Stage.maxX))
                || (Stage.minY < Stage.maxY && (origin.Y < Stage.minY || lastY > Stage.maxY)))
                throw new InvalidOperationException("The selected scan extends past the stage limits.");
        }

        private static async Task<(string Path, int CapturedTiles, int PlannedTiles)?> SaveTileScanAsync(
            string output, CameraMosaicPlan plan, bool zarr, IProgress<int>? progress, CancellationToken cancellationToken,
            IProgress<CameraTiffMosaicProgress>? finalizationProgress, CancellationToken stopAndSaveToken,
            CameraMosaicReplay? replay = null, double? requestedExposureMilliseconds = null, Action<double, double>? exposureApplied = null,
            Func<bool>? prepareFirstField = null, CameraZarr.NativePyramidCopy? acquiredPyramid = null,
            IProgress<(string Message, long Completed, long? Total)>? zarrFinalizationProgress = null)
        {
            var grid = plan.Grid;
            var origin = plan.Origin;
            var fieldSize = plan.FieldSize;
            int copiedFields = replay?.CapturedFields ?? 0;
            string frameName = Path.GetRandomFileName() + ".ome.tif";
            bool readPythonFocus = Properties.Settings.Default.PMicroscope;
            CameraFrameLayout? frameLayout = null;
            (Exception Error, int Column, int Row)? interruption = null;
            async ValueTask<BioImage?> CaptureTile(int index)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (stopAndSaveToken.IsCancellationRequested)
                    return null;
                if (replay != null && index < copiedFields)
                    return await Task.Run(() => replay.ReadFieldAsync(index, cancellationToken), cancellationToken);
                if (index == 0 && prepareFirstField != null && !prepareFirstField())
                    return null;
                var (column, row) = grid.GetTile(index);
                BioImage? frame = null;
                try
                {
                    var target = new PointD(origin.X + column * fieldSize.X, origin.Y + row * fieldSize.Y);
                    bool firstResumedField = replay != null && index == copiedFields;
                    if (firstResumedField)
                        SelectScanObjective(plan.ObjectiveIndex);
                    if (index != 0)
                        MoveScanStage(target);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (index != 0 || readPythonFocus)
                        VerifyScanPosition(target, fieldSize, column, row, readPythonFocus);
                    if (firstResumedField)
                        MoveCaptureFocus(plan.Focus!.Value, firstPlane: false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (firstResumedField && requestedExposureMilliseconds is double exposure)
                    {
                        if (stopAndSaveToken.IsCancellationRequested)
                            return null;
                        ApplyAcquisitionExposureMilliseconds(exposure, exposureApplied);
                    }
                    frame = await CaptureCameraFrameAsync(frameName, cancellationToken);
                    var current = CameraFrameLayout.Read(frame);
                    if (frame.Buffers[0].Plane is CameraPlane plane)
                        plane.RequestedExposureMilliseconds = requestedExposureMilliseconds;
                    if (replay != null)
                        replay.ValidateCameraFrame(frame, current);
                    else
                    {
                        frameLayout?.ValidateNext(current);
                        frameLayout ??= current;
                    }
                    var position = frame.Volume.Location;
                    SetCameraCalibration(frame,
                        new RectangleD(position.X, position.Y, fieldSize.X, fieldSize.Y), frame.PhysicalSizeZ);
                    ReportCapturedFrame(frame, keepFields: true);
                    return frame;
                }
                catch (Exception ex)
                {
                    frame?.Dispose();
                    if (ex is OperationCanceledException or OutOfMemoryException)
                        throw;
                    interruption = (ex, column, row);
                    return null;
                }
            }

            var editableRois = replay == null ? null : await replay.ReadEditableRoisAsync(cancellationToken);
            int captured = zarr
                ? (await CameraZarr.SaveMosaicAsync(output, plan, plan.Pyramidal, CaptureTile, progress, cancellationToken,
                    copiedFields, zarrFinalizationProgress, editableRois: editableRois, nativePyramid: acquiredPyramid,
                    recordRecovery: true))?.CapturedCount ?? 0
                : await CameraTiff.SaveMosaicAsync(output, plan, CaptureTile, progress, cancellationToken,
                    finalizationProgress, copiedFields, editableRois, recordRecovery: true);
            if (interruption is { } failure)
            {
                if (captured == 0)
                    ExceptionDispatchInfo.Throw(failure.Error);
                throw new CameraSlideScanInterruptedException(output, captured, grid.TileCount, failure.Row + 1, failure.Column + 1, failure.Error);
            }
            return captured == 0 ? null : (output, captured, grid.TileCount);
        }

        private static void VerifyScanPosition(PointD target, PointD fieldSize, int column, int row, bool readPythonFocus = false)
        {
            PointD actual;
            if (readPythonFocus)
            {
                // Refresh the cached X, Y and focus together before the Python camera frame uses them.
                if (!pMicroscope.GetPosition3D(out Point3D position, true))
                    throw new IOException("Python Microscope did not report the stage position and focus.");
                actual = new PointD(position.X, position.Y);
            }
            else
            {
                actual = ReadScanStagePosition();
            }
            // The stage must reach the requested grid cell before its pixels are written there.
            if (!(Math.Abs(actual.X - target.X) < fieldSize.X / 2 && Math.Abs(actual.Y - target.Y) < fieldSize.Y / 2))
                throw new IOException($"The stage did not reach tile {column + 1}, {row + 1}.");
        }

        private static PointD ReadScanStagePosition()
        {
            if (!Properties.Settings.Default.PMicroscope)
                return Stage.GetPosition(true);
            if (!pMicroscope.GetPosition(out PointD position, true))
                throw new IOException("Python Microscope did not report a stage position.");
            return position;
        }

        private static void MoveScanStage(PointD target)
        {
            if (!Stage.TrySetPosition(target.X, target.Y, refreshViewer: false))
                throw new IOException("The microscope could not move the stage.");
            if (Properties.Settings.Default.PycroManager && !Properties.Settings.Default.PMicroscope)
                MicroManager.core.waitForDevice(MicroManager.core.getXYStageDevice());
        }

        private static async Task<string?> CaptureZarrAsync(string? outputDirectory, bool pyramidal,
            CancellationToken cancellationToken, bool synchronousCapture = false, int? levelCount = null,
            string? filenamePrefix = null)
        {
            if (!HasDirectCamera)
                throw new NotSupportedException("OME-Zarr capture requires Python Microscope, Micro-Manager or a simulated camera.");
            BeginCameraAcquisition(preview: !synchronousCapture);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? output = GetAcquisitionPath(outputDirectory, ".ome.zarr", filenamePrefix);
                if (output == null)
                    return null;

                string frameName = Path.GetRandomFileName() + ".ome.tif";
                if (synchronousCapture)
                {
                    await CameraZarr.SaveAsync(output, 1, 0, pyramidal, _ => CaptureCameraFrame(frameName), null,
                        cancellationToken, synchronousCapture: true, levelCount: levelCount).ConfigureAwait(false);
                }
                else
                {
                    await CameraZarr.SaveSeriesAsync(output, new CameraSeries(1, 1, 0, TimeSpan.Zero), pyramidal,
                        async _ =>
                        {
                            var frame = await CaptureCameraFrameAsync(frameName, cancellationToken);
                            ReportCapturedFrame(frame);
                            return frame;
                        }, null, cancellationToken,
                        levelCount: levelCount).ConfigureAwait(false);
                }
                return output;
            }
            finally
            {
                EndPreviewAcquisition();
            }
        }

        private static ValueTask<BioImage> CaptureCameraFrameAsync(string name, CancellationToken cancellationToken,
            double? elapsedSeconds = null, bool synchronousCapture = false)
        {
            if (synchronousCapture || Properties.Settings.Default.PMicroscope || !Properties.Settings.Default.SimulateCamera)
                return ValueTask.FromResult(CaptureCameraFrame(name, elapsedSeconds));

            var acquisitionStartUtc = DateTimeOffset.UtcNow;
            // Read the stage and objective on the caller's context before rendering the simulated frame.
            Point3D position = GetPosition();
            PointD fieldSize = GetCurrentObjectiveViewSize();
            return new ValueTask<BioImage>(Task.Run(() =>
                CaptureSimulatedFrame(name, position, fieldSize, acquisitionStartUtc, elapsedSeconds), cancellationToken));
        }

        private static BioImage CaptureCameraFrame(string name, double? elapsedSeconds = null)
        {
            var acquisitionStartUtc = DateTimeOffset.UtcNow;
            if (Properties.Settings.Default.PMicroscope)
                return CapturePythonFrame(name, acquisitionStartUtc, elapsedSeconds);
            if (Properties.Settings.Default.SimulateCamera)
                return CaptureSimulatedFrame(name, GetPosition(), GetCurrentObjectiveViewSize(), acquisitionStartUtc, elapsedSeconds);

            BioImage image = MicroManager.TakeImage(name);
            try
            {
                SetFrameCoordinates(image, image.Volume.Location, MicroManager.core.getExposure() / 1000,
                    acquisitionStartUtc, elapsedSeconds);
                return image;
            }
            catch
            {
                image.Dispose();
                throw;
            }
        }

        private static BioImage CapturePythonFrame(string name, DateTimeOffset acquisitionStartUtc, double? elapsedSeconds)
        {
            if (!Enum.TryParse(Properties.Settings.Default.PCameraFormat, out PixelFormat format)
                || !Enum.IsDefined(format))
                throw new InvalidOperationException("Set a valid Python camera pixel format in Microscope Setup.");

            string rawPath = Path.Combine(Path.GetTempPath(), "bioimager-" + Guid.NewGuid().ToString("N"));
            var image = new BioImage(name);
            try
            {
                var (width, height, exposureSeconds) = pMicroscope.CaptureImage(rawPath);

                byte[] bytes = File.ReadAllBytes(rawPath);
                long rowBytes = ((long)width * Bitmap.GetPixelFormatSize(format) + 7) / 8;
                if (bytes.LongLength != checked(rowBytes * height))
                    throw new InvalidDataException("Python Microscope returned a frame that does not match the configured pixel format.");
                var buffer = new Bitmap(name, width, height, format, bytes, new ZCT(), 0);
                image.Buffers.Add(buffer);
                SetFrameCoordinates(image, GetPosition(), exposureSeconds, acquisitionStartUtc, elapsedSeconds);
                SetCameraCalibration(image, GetViewRectangle(false), 0);
                return image;
            }
            catch
            {
                image.Dispose();
                throw;
            }
            finally
            {
                File.Delete(rawPath);
            }
        }

        private static BioImage CaptureSimulatedFrame(string name, Point3D position, PointD fieldSize,
            DateTimeOffset acquisitionStartUtc, double? elapsedSeconds)
        {
            var field = new RectangleD(position.X, position.Y, fieldSize.X, fieldSize.Y);
            var image = new BioImage(name);
            try
            {
                lock (simulatedCameraSourceSync)
                {
                    var savedBackground = TabsView.StageCaptureViewer?.SavedStageBackground;
                    var source = savedBackground?.Image ?? MicroscopeSetup.simImage
                        ?? throw new InvalidOperationException("Select a simulated camera image in Microscope Setup.");
                    bool useSlide = SimulatedSlideCamera.IsSlide(source);
                    if (useSlide ? source.Resolutions.Count == 0 : source.Buffers.Count == 0)
                        throw new InvalidOperationException("The simulated camera image has no readable pixels.");

                    if (useSlide)
                    {
                        RectangleD sourceField = field;
                        if (savedBackground is { } background)
                        {
                            RectangleD bounds = background.Bounds;
                            PointD raster = SimulatedSlideCamera.SlideSize(source);
                            double scaleX = raster.X / bounds.W, scaleY = raster.Y / bounds.H;
                            sourceField = new RectangleD((field.X - bounds.X) * scaleX, (field.Y - bounds.Y) * scaleY,
                                field.W * scaleX, field.H * scaleY);
                        }
                        // The file-backed reader uses async I/O. Run it off the UI context for synchronous captures.
                        image.Buffers.Add(SynchronizationContext.Current != null && source.openSlideImage == null
                            ? Task.Run(() => SimulatedSlideCamera.Capture(source, name, sourceField)).GetAwaiter().GetResult()
                            : SimulatedSlideCamera.Capture(source, name, sourceField));
                    }
                    else
                    {
                        for (int c = 0; c < source.SizeC; c++)
                        {
                            image.Buffers.Add(source.Buffers[source.GetFrameIndex(0, c, 0)].Copy());
                            if (c < source.Channels.Count)
                                image.Channels.Add(source.Channels[c].Copy());
                        }
                    }
                    SetFrameCoordinates(image, position, Volatile.Read(ref simulatedCameraExposureMilliseconds) / 1000,
                        acquisitionStartUtc, elapsedSeconds);
                    SetCameraCalibration(image, field, source.PhysicalSizeZ);
                }
                return image;
            }
            catch
            {
                image.Dispose();
                throw;
            }
        }

        private static void SetFrameCoordinates(BioImage image, Point3D position, double exposureSeconds,
            DateTimeOffset acquisitionStartUtc, double? elapsedSeconds)
        {
            if (image.Buffers.Count == 0)
                throw new InvalidOperationException("The camera returned no image planes.");

            image.UpdateCoords(1, image.Buffers.Count, 1, BioImage.Order.CZT);
            for (int c = 0; c < image.Buffers.Count; c++)
            {
                var plane = image.Buffers[c];
                plane.Coordinate = new ZCT(0, c, 0);
                plane.Plane = new CameraPlane(acquisitionStartUtc, elapsedSeconds)
                    { Coordinate = plane.Coordinate, Location = position, Exposure = exposureSeconds };
                plane.Stats ??= Statistics.FromBytes(plane);
                if (c >= image.Channels.Count)
                    image.Channels.Add(new Channel(c, plane.BitsPerPixel, plane.RGBChannelsCount));
            }
            image.Volume.Location = position;
            image.littleEndian = true;
        }

        private static void SetCameraCalibration(BioImage image, RectangleD view, double zSpacing)
        {
            var position = image.Volume.Location;
            var resolution = new Resolution(image.SizeX, image.SizeY, image.Buffers[0].PixelFormat,
                view.W / image.SizeX, view.H / image.SizeY, zSpacing, position.X, position.Y, position.Z);
            if (image.Resolutions.Count == 0)
                image.Resolutions.Add(resolution);
            else
                image.Resolutions[0] = resolution;
            image.Volume.Width = view.W;
            image.Volume.Height = view.H;
        }

        private static void ShowAcquisition(BioImage image, bool newTab = false)
        {
            BioImage.AutoThreshold(image, false);
            image.StackThreshold(image.bitsPerPixel > 8);
            if (App.tabsView is { } tabs)
                tabs.AddCapturedImage(image, newTab);
            else
                Images.AddImage(image);
        }

        public static BioImage TakeImageStack()
        {
            return TakeImageStack(UpperLimit, LowerLimit, fInterVal);
        }

        public static BioImage TakeImageStack(double upperLimit, double lowerLimit, double interval)
        {
            return TakeImageStack(upperLimit, lowerLimit, interval, null, false);
        }

        internal static int GetStackPlaneCount(double upperLimit, double lowerLimit, double interval)
        {
            if (!double.IsFinite(upperLimit) || !double.IsFinite(lowerLimit) || upperLimit < lowerLimit)
                throw new ArgumentException("The upper focus limit must be at or above the lower limit.");
            if (!double.IsFinite(interval) || interval <= 0)
                throw new ArgumentException("The focus interval must be greater than zero.");

            double steps = (upperLimit - lowerLimit) / interval;
            if (!double.IsFinite(steps) || steps >= int.MaxValue)
                throw new ArgumentException("The focus interval produces too many planes.");
            // Treat a quotient within floating-point error of an integer as an exact step.
            double nearest = Math.Round(steps);
            double tolerance = 4 * (Math.BitIncrement(steps) - steps);
            return checked(1 + (int)(Math.Abs(steps - nearest) <= tolerance ? nearest : Math.Floor(steps)));
        }

        internal static BioImage TakeImageStack(double upperLimit, double lowerLimit, double interval,
            string? outputDirectory, bool pyramidal)
        {
            var saved = SaveImageStackSynchronously(upperLimit, lowerLimit, interval, outputDirectory, pyramidal);
            return saved is { } acquisition ? OpenSavedTiffStack(acquisition.Path) : null;
        }

        internal static (string Path, long UncompressedBytes, int CapturedSlices)? SaveImageStackSynchronously(
            double upperLimit, double lowerLimit, double interval, string? outputDirectory = null, bool pyramidal = false,
            bool omeZarr = false)
        {
            // Camera calls must stay on the invoking thread, including when a shortcut blocks the UI.
            return CaptureZStackAsync(upperLimit, lowerLimit, interval, CancellationToken.None,
                omeZarr, outputDirectory, pyramidal, progress: null, cancellationToken: CancellationToken.None,
                finalizationProgress: null, synchronousCapture: true).GetAwaiter().GetResult();
        }

        internal static BioImage OpenSavedTiffStack(string path)
        {
            var stack = BioImage.OpenOME(path, 0, tab: false, addToImages: false, tile: false,
                0, 0, 256, 256)
                ?? throw new IOException($"The Z-stack was saved to {path}, but the reader could not open it.");
            ShowAcquisition(stack);
            return stack;
        }

        public static BioImage[] TakeTiles(int width, int height, bool save = true, bool addToImages = true, bool newTab = false)
        {
            List<BioImage> captures = new List<BioImage>();
            bool moveRight = true;
            if (Properties.Settings.Default.PMicroscope)
            {
                Point3D position = GetPosition();
                // Refresh the position cached by the Python stage.
                SetPosition(position);
            }
            for (int y = 0; y < height; y++)
            {
                if (y != 0)
                    MoveFieldDown();
                for (int x = 0; x < width; x++)
                {
                    if (x != 0)
                    {
                        if (moveRight)
                            MoveFieldRight();
                        else
                            MoveFieldLeft();
                    }
                    var image = TakeImage(save, addToImages, newTab);
                    if (image != null)
                        captures.Add(image);
                    else if (HasDirectCamera)
                        return captures.ToArray();
                }
                moveRight = !moveRight;
            }
            return captures.ToArray();
        }
        /// It returns a rectangle that represents the viewable area of the current objective
        /// 
        /// @return A rectangle with the dimensions of the viewport.
        public static RectangleD GetObjectiveViewRectangle()
        {
            PointD fieldSize = GetCurrentObjectiveViewSize();
            PointD d = Stage.GetPosition(false);
            return new RectangleD(d.X, d.Y, fieldSize.X, fieldSize.Y);
        }
        private static PointD GetCurrentObjectiveViewSize()
        {
            try
            {
                if (Objectives != null)
                {
                    int index = Objectives.GetPosition();
                    if ((uint)index < (uint)Objectives.List.Count)
                    {
                        var objective = Objectives.List[index];
                        if (double.IsFinite(objective.ViewWidth) && objective.ViewWidth > 0 &&
                            double.IsFinite(objective.ViewHeight) && objective.ViewHeight > 0)
                            return new PointD(objective.ViewWidth, objective.ViewHeight);
                    }
                }
            }
            catch (Exception error)
            {
                System.Diagnostics.Trace.WriteLine($"Could not read the current objective view size: {error.Message}");
            }
            if (!(viewSize.X > 0 && viewSize.Y > 0 && double.IsFinite(viewSize.X) && double.IsFinite(viewSize.Y)) &&
                Properties.Settings.Default.SimulateCamera &&
                (TabsView.StageCaptureViewer?.SavedStageBackground?.Image ?? MicroscopeSetup.simImage) is { } slide &&
                SimulatedSlideCamera.IsSlide(slide) && slide.Resolutions.Count > 0)
                return SimulatedSlideCamera.NativeFieldSize(slide);
            return viewSize;
        }
        /// If the microscope is in PMicroscope mode, return the PMicroscope rectangle, otherwise return
        /// the stage rectangle
        /// 
        /// @param update Boolean value that determines whether the view rectangle should be updated or
        /// not.
        /// 
        /// @return A rectangle with the dimensions of the viewport.
        public static RectangleD GetViewRectangle(bool update)
        {
            PointD fieldSize = GetCurrentObjectiveViewSize();
            if (update)
            {
                PointD d = Stage.GetPosition(false);
                return new RectangleD(d.X, d.Y, fieldSize.X, fieldSize.Y);
            }
            else
            {
                if(Properties.Settings.Default.PMicroscope)
                {
                    return new RectangleD(PMicroscope.location.X, PMicroscope.location.Y, fieldSize.X, fieldSize.Y);
                }
                else
                {
                    PointD d = Stage.GetPosition(false);
                    return new RectangleD(d.X, d.Y, fieldSize.X, fieldSize.Y);
                }
            }
        }
        public static void Close()
        {
            PMicroscope.Stop();
        }
    }
}
