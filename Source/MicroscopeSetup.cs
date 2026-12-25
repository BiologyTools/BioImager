using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Drawing;
using System.Linq;
using System.Text;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Reflection;
using System.Diagnostics;
using System.Collections;
using System.Configuration;
using BioLib;
namespace BioImager
{
    public partial class MicroscopeSetup : Form
    {
        public static BioImage simImage = null;
        private readonly CheckBox[] oilObjectiveBoxes = new CheckBox[7];
        private readonly CheckBox[] fluorescenceObjectiveBoxes = new CheckBox[7];

        public MicroscopeSetup()
        {
            InitializeComponent();
            InitializeObjectiveFlags();
            if (!System.IO.Directory.Exists(Application.StartupPath + "//" + "Config"))
                System.IO.Directory.CreateDirectory(Application.StartupPath + "//" + "Config");
            Objectives_Load();

            simCameraBox.CheckedChanged -= simCameraBox_CheckedChanged;
            simCameraBox.Checked = Properties.Settings.Default.SimulateCamera;
            simCameraBox.CheckedChanged += simCameraBox_CheckedChanged;
            openFileDialog.Title = "Select a simulated camera image or whole slide";
            openFileDialog.Filter = "Microscope images|*.svs;*.ndpi;*.mrxs;*.scn;*.bif;*.tif;*.tiff;*.czi|All files|*.*";
            string path = Properties.Settings.Default.SimulatedImage;
            if (simCameraBox.Checked && File.Exists(path))
            {
                try
                {
                    LoadSimulatedImageAsync(path).GetAwaiter().GetResult();
                    imageLabel.Text = Path.GetFileName(path);
                }
                catch (Exception error)
                {
                    imageLabel.Text = "Could not open the saved camera image";
                    Trace.WriteLine($"Could not open simulated camera image: {error.Message}");
                }
            }
        }

        private void InitializeObjectiveFlags()
        {
            // The designer controls have already been DPI-scaled by InitializeComponent.
            // Position these columns relative to the final view-height column instead of
            // using unscaled form coordinates that can overlap its heading and inputs.
            int oilLeft = label49.Right + 28;
            var oilHeader = new Label
            {
                AutoSize = true,
                ForeColor = Color.White,
                Location = new Point(oilLeft, label49.Top),
                Text = "Oil"
            };
            Controls.Add(oilHeader);
            int fluorescenceLeft = oilLeft + Math.Max(56, oilHeader.Width + 24);
            var fluorescenceHeader = new Label
            {
                AutoSize = true,
                ForeColor = Color.White,
                Location = new Point(fluorescenceLeft, label49.Top),
                Text = "Fluorescence"
            };
            Controls.Add(fluorescenceHeader);
            ClientSize = new Size(Math.Max(ClientSize.Width, fluorescenceHeader.Right + 20), ClientSize.Height);

            TextBox[] names = { obj1Name, obj2Name, obj3Name, obj4Name, obj5Name, obj6Name, obj7Name };
            components ??= new Container();
            var toolTip = new ToolTip(components);
            for (int i = 0; i < names.Length; i++)
            {
                int objectiveIndex = i;
                oilObjectiveBoxes[i] = new CheckBox
                {
                    AutoSize = false,
                    Size = new Size(20, 20),
                    Location = new Point(oilLeft + (oilHeader.Width - 20) / 2,
                        names[i].Top + (names[i].Height - 20) / 2),
                    Name = $"objective{i + 1}OilBox",
                    AccessibleName = $"Objective {i + 1} oil immersion",
                    Visible = i < Microscope.Objectives.List.Count
                };
                toolTip.SetToolTip(oilObjectiveBoxes[i], "Checked: oil immersion. Unchecked: dry objective.");
                oilObjectiveBoxes[i].CheckedChanged += (_, _) =>
                    Microscope.Objectives.List[objectiveIndex].IsOil = oilObjectiveBoxes[objectiveIndex].Checked;
                Controls.Add(oilObjectiveBoxes[i]);

                fluorescenceObjectiveBoxes[i] = new CheckBox
                {
                    AutoSize = false,
                    Size = new Size(20, 20),
                    Location = new Point(fluorescenceLeft + (fluorescenceHeader.Width - 20) / 2,
                        names[i].Top + (names[i].Height - 20) / 2),
                    Name = $"objective{i + 1}FluorescenceBox",
                    AccessibleName = $"Objective {i + 1} fluorescence",
                    Visible = i < Microscope.Objectives.List.Count
                };
                fluorescenceObjectiveBoxes[i].CheckedChanged += (_, _) =>
                    Microscope.Objectives.List[objectiveIndex].IsFluorescence = fluorescenceObjectiveBoxes[objectiveIndex].Checked;
                Controls.Add(fluorescenceObjectiveBoxes[i]);
            }
        }

        private (TextBox Name, NumericUpDown Acquisition, NumericUpDown Locate, NumericUpDown LeftMove,
            NumericUpDown RightMove, NumericUpDown Focus, NumericUpDown Width, NumericUpDown Height,
            CheckBox Oil, CheckBox Fluorescence)[] ObjectiveRows() =>
        [
            (obj1Name, objectiveA1Box, objectiveL1Box, Obj1LMove, Obj1RMove, Obj1Focus, Obj1Width, Obj1Height, oilObjectiveBoxes[0], fluorescenceObjectiveBoxes[0]),
            (obj2Name, objectiveA2Box, objectiveL2Box, Obj2LMove, Obj2RMove, Obj2Focus, Obj2Width, Obj2Height, oilObjectiveBoxes[1], fluorescenceObjectiveBoxes[1]),
            (obj3Name, objectiveA3Box, objectiveL3Box, Obj3LMove, Obj3RMove, Obj3Focus, Obj3Width, Obj3Height, oilObjectiveBoxes[2], fluorescenceObjectiveBoxes[2]),
            (obj4Name, objectiveA4Box, objectiveL4Box, Obj4LMove, Obj4RMove, Obj4Focus, Obj4Width, Obj4Height, oilObjectiveBoxes[3], fluorescenceObjectiveBoxes[3]),
            (obj5Name, objectiveA5Box, objectiveL5Box, Obj5LMove, Obj5RMove, Obj5Focus, Obj5Width, Obj5Height, oilObjectiveBoxes[4], fluorescenceObjectiveBoxes[4]),
            (obj6Name, objectiveA6Box, objectiveL6Box, Obj6LMove, Obj6RMove, Obj6Focus, Obj6Width, Obj6Height, oilObjectiveBoxes[5], fluorescenceObjectiveBoxes[5]),
            (obj7Name, objectiveA7Box, objectiveL7Box, Obj7LMove, Obj7RMove, Obj7Focus, Obj7Width, Obj7Height, oilObjectiveBoxes[6], fluorescenceObjectiveBoxes[6])
        ];
        private void Objectives_Load()
        {
            string path = Application.StartupPath + "/Config/MicroscopeObjectives.json";
            if (File.Exists(path))
            {
                var saved = JsonConvert.DeserializeObject<List<Objectives.Objective>>(File.ReadAllText(path));
                var rows = ObjectiveRows();
                for (int i = 0; i < Math.Min(saved?.Count ?? 0, Microscope.Objectives.List.Count); i++)
                {
                    var objective = saved![i];
                    var row = rows[i];
                    if (!string.IsNullOrEmpty(objective.Name))
                        row.Name.Text = objective.Name;
                    row.Acquisition.Value = (decimal)objective.AcquisitionExposure;
                    row.Locate.Value = (decimal)objective.LocateExposure;
                    row.LeftMove.Value = (decimal)objective.MoveAmountL;
                    row.RightMove.Value = (decimal)objective.MoveAmountR;
                    row.Focus.Value = (decimal)objective.FocusMoveAmount;
                    row.Width.Value = (decimal)objective.ViewWidth;
                    row.Height.Value = (decimal)objective.ViewHeight;
                    row.Oil.Checked = objective.IsOil;
                    row.Fluorescence.Checked = objective.IsFluorescence;
                }
            }
            UpdateObjectives();
            //If setup not run we run it.
            if (Properties.Settings.Default.Setup)
            {
                Show();
                Properties.Settings.Default.Setup = false;
            }
        }

        private void objectiveA1Box_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[0].AcquisitionExposure = (int)objectiveA1Box.Value;
        }
        private void objectiveA2Box_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[1].AcquisitionExposure = (int)objectiveA2Box.Value;
        }
        private void objectiveA3Box_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[2].AcquisitionExposure = (int)objectiveA3Box.Value;
        }
        private void objectiveA4Box_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[3].AcquisitionExposure = (int)objectiveA4Box.Value;
        }
        private void objectiveA5Box_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[4].AcquisitionExposure = (int)objectiveA5Box.Value;
        }
        private void objectiveA6Box_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[5].AcquisitionExposure = (int)objectiveA6Box.Value;
        }
        private void objectiveA7Box_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[6].AcquisitionExposure = (int)objectiveA7Box.Value;
        }
        private void objectiveL1Box_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[0].LocateExposure = (int)objectiveL1Box.Value;
        }
        private void objectiveL2Box_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[1].LocateExposure = (int)objectiveL2Box.Value;
        }
        private void objectiveL3Box_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[2].LocateExposure = (int)objectiveL3Box.Value;
        }
        private void objectiveL4Box_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[3].LocateExposure = (int)objectiveL4Box.Value;
        }
        private void objectiveL5Box_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[4].LocateExposure = (int)objectiveL5Box.Value;
        }
        private void objectiveL6Box_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[5].LocateExposure = (int)objectiveL6Box.Value;
        }
        private void objectiveL7Box_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[6].LocateExposure = (int)objectiveL7Box.Value;
        }
        private void Obj1RMove_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[0].MoveAmountR = (double)Obj1RMove.Value;
        }
        private void Obj2RMove_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[1].MoveAmountR = (double)Obj2RMove.Value;
        }
        private void Obj3RMove_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[2].MoveAmountR = (double)Obj3RMove.Value;
        }
        private void Obj4RMove_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[3].MoveAmountR = (double)Obj4RMove.Value;
        }
        private void Obj5RMove_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[4].MoveAmountR = (double)Obj5RMove.Value;
        }
        private void Obj6RMove_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[5].MoveAmountR = (double)Obj6RMove.Value;
        }
        private void Obj7RMove_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[6].MoveAmountR = (double)Obj7RMove.Value;
        }
        private void Obj1LMove_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[0].MoveAmountL = (double)Obj1LMove.Value;
        }
        private void Obj2LMove_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[1].MoveAmountL = (double)Obj2LMove.Value;
        }
        private void Obj3LMove_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[2].MoveAmountL = (double)Obj3LMove.Value;
        }
        private void Obj4LMove_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[3].MoveAmountL = (double)Obj4LMove.Value;
        }
        private void Obj5LMove_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[4].MoveAmountL = (double)Obj5LMove.Value;
        }
        private void Obj6LMove_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[5].MoveAmountL = (double)Obj6LMove.Value;
        }
        private void Obj7LMove_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[6].MoveAmountL = (double)Obj7LMove.Value;
        }
        private void Obj1Focus_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[0].FocusMoveAmount = (double)Obj1Focus.Value;
        }
        private void Obj2Focus_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[1].FocusMoveAmount = (double)Obj2Focus.Value;
        }
        private void Obj3Focus_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[2].FocusMoveAmount = (double)Obj3Focus.Value;
        }
        private void Obj4Focus_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[3].FocusMoveAmount = (double)Obj4Focus.Value;
        }
        private void Obj5Focus_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[4].FocusMoveAmount = (double)Obj5Focus.Value;
        }
        private void Obj6Focus_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[5].FocusMoveAmount = (double)Obj6Focus.Value;
        }
        private void Obj7Focus_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[6].FocusMoveAmount = (double)Obj7Focus.Value;
        }
        private void Obj1Width_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[0].ViewWidth = (double)Obj1Width.Value;
        }
        private void Obj2Width_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[1].ViewWidth = (double)Obj2Width.Value;
        }
        private void Obj3Width_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[2].ViewWidth = (double)Obj3Width.Value;
        }
        private void Obj4Width_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[3].ViewWidth = (double)Obj4Width.Value;
        }
        private void Obj5Width_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[4].ViewWidth = (double)Obj5Width.Value;
        }
        private void Obj6Width_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[5].ViewWidth = (double)Obj6Width.Value;
        }
        private void Obj7Width_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[6].ViewWidth = (double)Obj7Width.Value;
        }
        private void Obj1Height_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[0].ViewHeight = (double)Obj1Height.Value;
        }
        private void Obj2Height_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[1].ViewHeight = (double)Obj2Height.Value;
        }
        private void Obj3Height_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[2].ViewHeight = (double)Obj3Height.Value;
        }
        private void Obj4Height_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[3].ViewHeight = (double)Obj4Height.Value;
        }
        private void Obj5Height_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[4].ViewHeight = (double)Obj5Height.Value;
        }
        private void Obj6Height_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[5].ViewHeight = (double)Obj6Height.Value;
        }
        private void Obj7Height_ValueChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[6].ViewHeight = (double)Obj7Height.Value;
        }
        private void obj1Name_TextChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[0].Name = obj1Name.Text;
        }
        private void obj2Name_TextChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[1].Name = obj2Name.Text;
        }
        private void obj3Name_TextChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[2].Name = obj3Name.Text;
        }
        private void obj4Name_TextChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[3].Name = obj4Name.Text;
        }
        private void obj5Name_TextChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[4].Name = obj5Name.Text;
        }
        private void obj6Name_TextChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[5].Name = obj6Name.Text;
        }
        private void obj7Name_TextChanged(object sender, EventArgs e)
        {
            Microscope.Objectives.List[6].Name = obj7Name.Text;
        }

        private void UpdateObjectives()
        {
            var rows = ObjectiveRows();
            for (int i = 0; i < Microscope.Objectives.List.Count; i++)
            {
                var objective = Microscope.Objectives.List[i];
                var row = rows[i];
                objective.Name = row.Name.Text;
                objective.AcquisitionExposure = (double)row.Acquisition.Value;
                objective.LocateExposure = (double)row.Locate.Value;
                objective.MoveAmountL = (double)row.LeftMove.Value;
                objective.MoveAmountR = (double)row.RightMove.Value;
                objective.FocusMoveAmount = (double)row.Focus.Value;
                objective.ViewWidth = (double)row.Width.Value;
                objective.ViewHeight = (double)row.Height.Value;
                objective.IsOil = row.Oil.Checked;
                objective.IsFluorescence = row.Fluorescence.Checked;
            }
        }
        private void MicroscopeSetup_FormClosing(object sender, FormClosingEventArgs e)
        {
            UpdateObjectives();
            string j = JsonConvert.SerializeObject(Microscope.Objectives.List, Formatting.None);
            System.IO.File.WriteAllText(Application.StartupPath + "/Config/MicroscopeObjectives.json", j);
            Properties.Settings.Default.Save();
            e.Cancel = true;
            this.Hide();
        }

        private async void setImageBut_Click(object sender, EventArgs e)
        {
            if (openFileDialog.ShowDialog(this) != DialogResult.OK)
                return;
            await SelectSimulatedImageAsync(openFileDialog.FileName);
        }

        private async void simCameraBox_CheckedChanged(object sender, EventArgs e)
        {
            Properties.Settings.Default.SimulateCamera = simCameraBox.Checked;
            string path = Properties.Settings.Default.SimulatedImage;
            if (simCameraBox.Checked && simImage == null && setImageBut.Enabled && File.Exists(path))
                await SelectSimulatedImageAsync(path);
        }

        private async Task SelectSimulatedImageAsync(string path)
        {
            setImageBut.Enabled = false;
            try
            {
                await LoadSimulatedImageAsync(path);
                Properties.Settings.Default.SimulatedImage = path;
                Properties.Settings.Default.Save();
                imageLabel.Text = Path.GetFileName(path);
            }
            catch (Exception error)
            {
                MessageBox.Show(this, error.Message, "Simulated Camera", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                setImageBut.Enabled = true;
            }
        }

        private static async Task LoadSimulatedImageAsync(string path)
        {
            BioImage source = await Task.Run(async () => SimulatedSlideCamera.TryOpenNative(path) ??
                await BioImage.OpenFileAsync(path, 0, false, false).ConfigureAwait(false)).ConfigureAwait(false);
            try
            {
                if (source == null || (SimulatedSlideCamera.IsSlide(source)
                    ? source.Resolutions.Count == 0 || source.Resolutions[0].SizeX <= 0 || source.Resolutions[0].SizeY <= 0
                    : source.Buffers.Count == 0))
                    throw new InvalidDataException("The selected file did not provide a readable camera image.");
                Microscope.SetSimulatedCameraImage(source);
            }
            catch
            {
                source?.openSlideImage?.Dispose();
                source?.Dispose();
                throw;
            }
        }
        public static bool SettingExist(string settingName)
        {
            return Properties.Settings.Default.Properties.Cast<SettingsProperty>().Any(prop => prop.Name == settingName);
        }

        private void SetGetProperty(object sender, EventArgs e)
        {
            string name = (string)((Button)sender).Tag;
            Function f;
            if (Function.Functions.ContainsKey(name))
            {
                f = Function.Functions[name];
            }
            else
            {
                f = new Function();
                f.Name = name;
            }
            FunctionForm form = new FunctionForm(f);
            if (form.ShowDialog() != DialogResult.OK)
                return;
            if (!SettingExist(name))
            {
                SettingsProperty sp = new SettingsProperty(name);
                sp.DefaultValue = form.Func.Serialize();
                sp.Name = name;
                Properties.Settings.Default.Properties.Add(sp);
            }
            else
            {
                Properties.Settings.Default[name] = form.Func.Serialize();
            }
            form.Dispose();
        }

        private void SetProperty(object sender, EventArgs e)
        {
            string name = (string)((Button)sender).Tag;
            Function f;
            if (Function.Functions.ContainsKey(name))
            {
                f = Function.Functions[name];
            }
            else
            {
                f = new Function();
                f.Name = name;
            }
            FunctionForm form = new FunctionForm(f);
            if (form.ShowDialog() != DialogResult.OK)
                return;
            if (!SettingExist(f.Name))
            {
                SettingsProperty sp = new SettingsProperty(name);
                sp.DefaultValue = form.Func.Serialize();
                sp.Name = name;
                Properties.Settings.Default.Properties.Add(sp);
            }
            else
                Properties.Settings.Default[name] = form.Func.Serialize();
            form.Dispose();
        }

        private void useLibBox_CheckedChanged(object sender, EventArgs e)
        {
            
        }

        private void setLibBut_Click(object sender, EventArgs e)
        {
            App.lib.Show();
        }

        private void pythonMicroscopeBut_Click(object sender, EventArgs e)
        {
            PythonMicroscope.MicroscopeSetup pm = new PythonMicroscope.MicroscopeSetup();
            pm.Show();
        }
    }
}
