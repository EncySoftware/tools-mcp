using System.ComponentModel;
using ModelContextProtocol.Server;

namespace ToolsMcp;

public sealed record CuttingPass(string? Material=null,string? Operation=null,double? ApMm=null,double? AeMm=null,
    string? Coolant=null,string? Machine=null,string? Assembly=null,double? CuttingDiameterMm=null,int? Teeth=null,
    double? MachineMaxRpm=null,double? AssemblyMaxRpm=null,double? MachineMaxFeedMmMin=null,double? AssemblyMaxFeedMmMin=null,
    int Offset=0,int Size=20,int? OnlyCondition=null,string? LibraryId=null,string? AssemblyId=null);
public sealed record PersonalCuttingInput(CuttingPass Context,string ConditionKey,double Rpm,double FeedMmMin,
    string Source,DateOnly VerifiedOn,bool Confirmed);

public partial class ComponentTools
{
    [McpServerTool(Name="review_cutting_conditions",ReadOnly=true),Description(
        "Match a manufacturer's article or series feeds and speeds to this pass. Specify material, operation or supplier operation code, apMm, aeMm, coolant and known limits. " +
        "For turning specify the workpiece cutting diameter for rpm conversion. All limits are supplied facts; missing conditions remain unverified. " +
        "Returns publisher ranges, conversions, checked limits and separately the caller's private tested corrections. " +
        "limitSource says where the upper limits come from, or that there is nothing to compare with. Staff permission required.")]
    public Task<string> ReviewCuttingConditions(string id,CuttingPass context) => Replies.WithToken(tokens,async token=>{
        if(Ids.Of(id) is not { } cid)return Ids.NotAComponent(id);
        try{return (await api.ReviewCutting(cid,context,token)).ToJsonString();}
        catch(ToolsHttpException e) when(Replies.IsNotFound(e)){return NoConditions(cid,context);}
    });

    [McpServerTool(Name="save_personal_cutting_setting"),Description(
        "Save the signed-in employee's tested fixed spindle rpm and table feed for an exact supplier condition and their machine, material, " +
        "assembly and operation. Supply a condition key from review_cutting_conditions, source and verification date. " +
        "Ask the operator to confirm the values before setting confirmed=true. The manufacturer's values remain available separately.")]
    public Task<string> SavePersonalCuttingSetting(string id,CuttingPass context,string conditionKey,double rpm,double feedMmMin,
        string source,DateOnly verifiedOn,bool confirmed=false) => Replies.WithToken(tokens,async token=>{
        if(Ids.Of(id) is not { } cid)return Ids.NotAComponent(id);
        if(!confirmed)return "ERROR: confirm the personally tested speed/feed, context, date and source.";
        try{return (await api.SavePersonalCutting(cid,new(context,conditionKey,rpm,feedMmMin,source,verifiedOn,true),token)).ToJsonString();}
        catch(ToolsHttpException e) when(Replies.IsNotFound(e)){return NoConditions(cid,context);}
    });

    /** The site does not say which of them it is; get_cutting_stats words it the same way. */
    private static string NoConditions(string id,CuttingPass context) =>
        $"ERROR: cutting conditions for component {id} are unavailable. Check the component id"+
        (context.AssemblyId==null?" and":", the assembly id and")+" the account's access to cutting data.";
}
