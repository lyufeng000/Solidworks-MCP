using System.Runtime.InteropServices;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    // Dual interfaces from the installed CAMWorks type library. Keep declaration order,
    // including intervening members, because the default IDispatch only exposes the base object.
    [ComImport, Guid("C39E5BE7-A82A-4B02-B4DF-A23AD6C9162A"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    interface ICWMillWorkpiece
    {
        void GetOffset(out double odPositiveXOffSet, out double odPositiveYOffSet, out double odPositiveZOffSet,
            out double odNegativeXOffSet, out double odNegativeYOffSet, out double odNegativeZOffSet,
            [MarshalAs(UnmanagedType.VariantBool)] out bool obIsXUniform,
            [MarshalAs(UnmanagedType.VariantBool)] out bool obIsYUniform,
            [MarshalAs(UnmanagedType.VariantBool)] out bool obIsZUniform);
        void SetOffset(double idPositiveXOffSet, double idPositiveYOffSet, double idPositiveZOffSet, double idNegativeXOffSet,
            double idNegativeYOffSet, double idNegativeZOffSet, [MarshalAs(UnmanagedType.VariantBool)] bool ibIsXUniform,
            [MarshalAs(UnmanagedType.VariantBool)] bool ibIsYUniform, [MarshalAs(UnmanagedType.VariantBool)] bool ibIsZUniform);
        int GetMillWorkpieceType();
        [return: MarshalAs(UnmanagedType.VariantBool)] bool DefineWorkpieceAsBoundingBox(double idPositiveXOffSet,
            double idPositiveYOffSet, double idPositiveZOffSet, double idNegativeXOffSet, double idNegativeYOffSet,
            double idNegativeZOffSet, [MarshalAs(UnmanagedType.VariantBool)] bool ibIsXUniform,
            [MarshalAs(UnmanagedType.VariantBool)] bool ibIsYUniform, [MarshalAs(UnmanagedType.VariantBool)] bool ibIsZUniform);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool GetWorkpieceBoundingBoxParams(out double odPositiveXOffSet,
            out double odPositiveYOffSet, out double odPositiveZOffSet, out double odNegativeXOffSet,
            out double odNegativeYOffSet, out double odNegativeZOffSet,
            [MarshalAs(UnmanagedType.VariantBool)] out bool obIsXUniform,
            [MarshalAs(UnmanagedType.VariantBool)] out bool obIsYUniform,
            [MarshalAs(UnmanagedType.VariantBool)] out bool obIsZUniform);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool DefineWorkpieceFromSWSketch(
            [MarshalAs(UnmanagedType.BStr)] string strSketchName, double dDepth,
            [MarshalAs(UnmanagedType.VariantBool)] bool var_bReverseDirection);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool GetWorkpieceFromSWSketchParams(
            [MarshalAs(UnmanagedType.BStr)] out string strSketchName, out double dDepth,
            [MarshalAs(UnmanagedType.VariantBool)] out bool var_bReverseDirection);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool DefineWorkpieceFromSTL(
            [MarshalAs(UnmanagedType.BStr)] string strSTLFilePath, int lengthUnitsType,
            [MarshalAs(UnmanagedType.BStr)] string strSWCoordinateSystemName);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool GetWorkpieceFromSTLParam(
            [MarshalAs(UnmanagedType.BStr)] out string strSTLFilePath, out int lengthUnitsType,
            [MarshalAs(UnmanagedType.BStr)] out string strSWCoordinateSystemName);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool GetBoundingBoxSize(out double dXMin, out double dYMin,
            out double dZMin, out double dXMax, out double dYMax, out double dZMax);
    }

    [ComImport, Guid("4EDDCA74-325A-11D6-A9A7-00062999E55F"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    interface ICWMillOperation
    {
        int ReadOpernType();
        void DeleteAllFeatures();
        double GetMachiningDepth([MarshalAs(UnmanagedType.IDispatch)] object pFeat);
        void SetMachiningDepth([MarshalAs(UnmanagedType.IDispatch)] object pFeat, double dMcDepth);
        void SetMachiningDepthAll(double dMcDepth);
        [return: MarshalAs(UnmanagedType.IDispatch)] object IGetNCParam();
    }

    [ComImport, Guid("3DC6FB05-9C9F-42A4-8532-F1B7892CF3AA"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    interface ICWNCParam4
    {
        void GetZFeedrate(out double dZFeedrate, [MarshalAs(UnmanagedType.VariantBool)] out bool bPercentage);
        void SetZFeedrate(double dZFeedrate, [MarshalAs(UnmanagedType.VariantBool)] bool bPercentage);
        void GetLeadinFeedrate(out double dLeadinFeedrate, [MarshalAs(UnmanagedType.VariantBool)] out bool bPercentage);
        void SetLeadinFeedrate(double dLeadinFeedrate, [MarshalAs(UnmanagedType.VariantBool)] bool bPercentage);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool GetLinkSFStatus();
        void SetLinkSFStatus([MarshalAs(UnmanagedType.VariantBool)] bool bLinkLib);
        double GetSpndlSpeed();
        void SetSpndlSpeed(double dSpeed);
        void GetRpdPlnPrms(out double dDepth, out int eCWRapidPlaneType);
        void SetRpdPlnPrms(double dDepth, int eCWRapidPlaneType);
        void GetClrPlanePrms(out double dDepth, out int eCWClearancePlaneType);
        void SetClrPlanePrms(double dDepth, int eCWClearancePlaneType);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool GetClrPlaneUseSetupStatus();
        void SetClrPlaneUseSetupStatus([MarshalAs(UnmanagedType.VariantBool)] bool bUseSetup);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool GetRpdPlaneUseSetupStatus();
        void SetRpdPlaneUseSetupStatus([MarshalAs(UnmanagedType.VariantBool)] bool bUseSetup);
        int GetTlpComp();
        void SetTlpComp(int eTlpComp);
        int GetCNCComp();
        void SetCNCComp(int cwCUTCOM_e);
        int GetRetractType();
        void SetRetractType(int eRetractType);
        double ReadXYFeed();
        void WriteXYFeed(double arg0);
        int ReadFeedPlaneType();
        void WriteFeedPlaneType(int arg0);
        double ReadFeedPlaneDistance();
        void WriteFeedPlaneDistance(double arg0);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool ReadUseSkimPlane();
        void WriteUseSkimPlane([MarshalAs(UnmanagedType.VariantBool)] bool arg0);
        double ReadSkimPlaneDistance();
        void WriteSkimPlaneDistance(double arg0);
        int ReadRetractPlaneType();
        void WriteRetractPlaneType(int arg0);
        double ReadSurfaceFeed();
        void WriteSurfaceFeed(double arg0);
        double ReadFeedPerTooth();
        void WriteFeedPerTooth(double arg0);
        void GetRotaryAxisMode(out int olRotaryAxisMode);
        void SetRotaryAxisMode(int ilRotaryAxisMode);
        void GetPolarInterpolation([MarshalAs(UnmanagedType.VariantBool)] out bool obIsPolarInterpolation);
        void SetPolarInterpolation([MarshalAs(UnmanagedType.VariantBool)] bool ibIsPolarInterpolation);
        void GetSpindleDirection(out int olSpindleDirection);
        void SetSpindleDirection(int ilSpindleDirection);
        void GetHomePosition(out double odHomeX, out double odHomeY, out double odHomeZ);
        int GetCutComComputer();
        int GetCutComControl();
        double GetZFeedrate();
        [return: MarshalAs(UnmanagedType.VariantBool)] bool GetUseCurrentMachiningDepthForFeedPlane();
        void GetLeadoutFeedrate(out double odLeadoutFeedrate);
        double GetZFeedratePercent();
        double GetLeadinFeedratePercent();
        double GetZLeadinDistance();
        double GetLockSpindleSpeed();
        void SetLockSpindleSpeed([MarshalAs(UnmanagedType.VariantBool)] bool bLock);
        int GetSpeedFeedMethod();
        void SetSpeedFeedMethod(int cwSpeedFeedMethod_e);
        void GetZFeedrate2(out double dZFeedrate, [MarshalAs(UnmanagedType.VariantBool)] out bool bPercentage);
        void GetLeadoutFeedrate2(out double dLeadoutFeedrate, [MarshalAs(UnmanagedType.VariantBool)] out bool bPercentage);
        void SetLeadoutFeedrate2(double dLeadoutFeedrate, [MarshalAs(UnmanagedType.VariantBool)] bool bPercentage);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool ReadLinkToTool();
        void WriteLinkToTool([MarshalAs(UnmanagedType.VariantBool)] bool arg0);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool GetIsLockSpindleSpeed();
    }
}
