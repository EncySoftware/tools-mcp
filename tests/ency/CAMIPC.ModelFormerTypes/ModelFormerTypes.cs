namespace CAMIPC.ModelFormerTypes;

public enum THoleTopLevelMode { htlmAutoByWorkpiece, htlmManual, htlmAutoByFeature, htlmDefault }
public enum THoleBottomLevelMode { hblmAutoByFeature, hblmAutoByModel, hblmManual, hblmDefault }
public enum THoleDrillTipCompensation { hdtNone, hdtToolTip, hdtLength, hdtAuto }

public interface ICamIpcModelItem
{
    string get_Caption();
}

public interface ICamIpcHoleModelItem
{
    double get_Diameter();
    double get_TopLevel();
    THoleTopLevelMode get_TopLevelMode();
    double get_BottomLevel();
    THoleBottomLevelMode get_BottomLevelMode();
    THoleDrillTipCompensation get_DrillTipCompensation();
}
