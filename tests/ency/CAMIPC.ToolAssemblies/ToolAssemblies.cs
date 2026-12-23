namespace CAMIPC.ToolAssemblies;

public interface ICamIpcTechOperationWithToolAssembly
{
    int get_ToolNodeID();
    void SetTool(int toolNodeId);
}
