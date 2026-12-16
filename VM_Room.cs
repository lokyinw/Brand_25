using System.ComponentModel;
using System.Runtime.CompilerServices;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace Brand_25
{
    public class VM_Room : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }

        public Room Room { get; }
        public string Number => GetParameterValue(Room, "Number");
        public string Name => GetParameterValue(Room, "Name");
        public string PhaseName => GetPhaseName(Room);
        public string DesignOptionName => GetDesignOptionParameterValue(Room);
        public bool IsUnbounded { get; }
        public bool IsUnplaced { get; }
        public string LevelName => GetLevelName(Room);

        // True when a plan level was supplied and this room sits on a different one.
        public bool IsOnOtherLevel { get; }

        // Greyed-out rooms are still listed but can never be selected.
        public bool ShouldBeGrayedOut => IsUnbounded || IsUnplaced || IsOnOtherLevel;

        private bool _isSelected;
        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                // A greyed-out room can never be selected, whatever calls this (the row's
                // checkbox, a multi-row click, or code).
                if (value && ShouldBeGrayedOut) return;
                if (_isSelected == value) return;
                _isSelected = value;
                OnPropertyChanged();
            }
        }

        // planLevelId: when supplied, rooms on any other level are greyed out (still shown,
        // but not selectable). Leave it null to apply no level restriction.
        public VM_Room(Room room, ElementId planLevelId = null)
        {
            Room = room;
            IsOnOtherLevel = planLevelId != null && room.LevelId != planLevelId;
            double area = room.Area;
            bool hasLocationPoint = room.Location is LocationPoint;
            IsUnbounded = area == 0 && hasLocationPoint;
            IsUnplaced = area == 0 && !hasLocationPoint;
            IsSelected = !(IsUnbounded || IsUnplaced) && false;
        }

        private string GetParameterValue(Room room, string parameterName, string defaultValue = "None")
        {
            foreach (Parameter param in room.Parameters)
            {
                if (param.Definition.Name == parameterName)
                {
                    return param.AsValueString() ?? defaultValue;
                }
            }
            return defaultValue;
        }

        private string GetLevelName(Room room)
        {
            return room.Document.GetElement(room.LevelId)?.Name ?? "None";
        }

        private string GetPhaseName(Room room)
        {
            foreach (Parameter param in room.Parameters)
            {
                if (param.Definition.Name == "Phase")
                {
                    return param.AsValueString() ?? "None";
                }
            }
            return "None";
        }

        private string GetDesignOptionParameterValue(Room room)
        {
            foreach (Parameter param in room.Parameters)
            {
                if (param.Definition.Name == "Design Option" && param.StorageType == StorageType.String)
                {
                    return param.AsValueString() ?? "Main Model";
                }
            }
            return "Main Model";
        }
    }
}