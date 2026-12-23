namespace CAMIPC.FeatureFinder;

public enum TCamApiFeatureType { caftUnknown, caftHole, caftComplexHole, caftPocket }
public enum TCamApiPocketType { captPocket, captBoss, captSide }

public interface ICamIpcFeature
{
    string get_Id();
    TCamApiFeatureType get_FeatureType();
    bool get_IsValid();
    double get_ZMin();
    double get_ZMax();
    int get_SubFeatureCount();
    ICamIpcFeature get_SubFeature(int index);
}

public interface ICamIpcHoleFeature
{
    double get_Diameter();
    double get_Height();
    double get_TipAngle();
    bool get_IsBlind();
    bool get_IsCrossHole();
    double get_ThreadOD();
    double get_ThreadHeight();
    double get_ThreadZMin();
    double get_ThreadZMax();
    double get_ChamferSize();
    double get_ChamferAngle();
}

public interface ICamIpcPocketFeature
{
    double get_Height();
    double get_BottomRadius();
    double get_MinCornerRadius();
    TCamApiPocketType get_PocketType();
    bool get_IsThroughFeature();
}
