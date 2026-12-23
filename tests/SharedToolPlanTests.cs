using System.Text.Json;
using System.Text.Json.Nodes;
using ToolsMcp;
using Xunit;

public class SharedToolPlanTests
{
    static PlanRow Row(string id,string machine="mill") => new(new(id,new(Operation:"slot",Width:10,Depth:5,NoInsideCorner:true),machine));
    static PlanHit Hit(string id,string source="catalogue",string? insert=null) =>
        new(new(source,id,null,null,null,insert,null,null),id,10,5,"fit");

    [Fact] public void ReusesTheSamePhysicalCombinationInsteadOfSelectingFirstHitIndependently()
    {
        var a=Row("rough"); var b=Row("finish");
        a.Hits.AddRange([Hit("A"),Hit("B")]); b.Hits.AddRange([Hit("C"),Hit("B")]);
        var result=JsonSerializer.SerializeToNode(SharedToolPlan.Select([a,b]),AuditOutput.Json)!;
        Assert.Equal(1,(int)result["distinctTools"]!);
        Assert.Equal(2,(int)result["individualSelection"]!["distinctTools"]!);
        Assert.Equal("B",a.Selected!.Key.ToolId);Assert.Equal("B",b.Selected!.Key.ToolId);
        Assert.Equal(0,(int)result["changesInGivenOrder"]!);
    }
    [Fact] public void SeparatesMachinesInsertIdentitiesAndUnavailableOperations()
    {
        var a=Row("a");var b=Row("b");var c=Row("c","lathe2");var d=Row("d");
        a.Hits.Add(Hit("holder",insert:"left"));b.Hits.Add(Hit("holder",insert:"right"));
        c.Hits.Add(Hit("holder",insert:"left"));d.Questions.Add("width");
        var result=JsonSerializer.SerializeToNode(SharedToolPlan.Select([a,b,c,d]),AuditOutput.Json)!;
        Assert.Equal(3,(int)result["distinctTools"]!);Assert.Null(result["changesInGivenOrder"]);
        Assert.Equal("needs_input",(string?)result["operations"]![3]!["status"]);
    }
    [Fact] public void PrefersInstalledToolsAndRetainsAlreadyAssignedAmongEqualChoices()
    {
        var a=Row("a"); var b=Row("b");
        a.Hits.AddRange([Hit("common"),Hit("unused","machineMagazine"),Hit("already","machineMagazine") with {AlreadyAssigned=true}]);
        b.Hits.Add(Hit("common")); SharedToolPlan.Select([a,b]);
        Assert.Equal("already",a.Selected!.Key.ToolId);Assert.Equal("common",b.Selected!.Key.ToolId);
    }

    [Fact] public void ProjectPlanKeepsTheSourceOfTheWidthActuallyUsed()
    {
        var milling = new OperationBrief(Operation:"slot", Width:12, Depth:4, NoInsideCorner:true)
            { WidthSource="rectangularInsideContour" };
        var review=new GeometryReview("needsInput",["assignedTool"],[]);
        var a=new ProjectAuditRow("one","Pocket","TSTPocketingOp",null,null,null,review,milling);
        var audit=new AuditReport(1,"test.stcp","metric",0,[a,a with {OperationId="two"}],[],[]);
        var rows=ProjectToolPlan.Rows(audit,new Dictionary<string,ProjectPlanGeometry>{{"two",new("two",WidthMm:10)}});
        Assert.Equal("rectangularInsideContour",rows[0].Step.Geometry.WidthSource);
        Assert.Equal("user",rows[1].Step.Geometry.WidthSource);
        Assert.Equal(10,rows[1].Step.Geometry.Width);
    }

    [Fact] public void ProjectPlannerUsesTheKnownMagazineAndRejectsConflictingHoleDimensions()
    {
        var drill=new AuditCutter("42","D10","Drill",10,48,118,"AxisS",2,"machineMagazine",Identity:"guid");
        var tooShort=drill with {Id="43",ReachMm=41};var elsewhere=drill with {Id="44",Magazine="Turret"};
        var review=new GeometryReview("fitsGeometry",[],[],[new(10,40,"through",false,2)]);
        var first=new ProjectAuditRow("one","Drill","HoleMachiningOp",null,"42",drill,review,Machine:"MX");
        var second=first with {OperationId="two"};
        var audit=new AuditReport(1,"test.stcp","metric",0,[first,second],[drill,tooShort,elsewhere],[]);
        var rows=ProjectToolPlan.Rows(audit,new Dictionary<string,ProjectPlanGeometry> {["two"]=new("two",WidthMm:8)});
        Assert.Equal("42",Assert.Single(rows[0].Hits).Key.ToolId);
        Assert.True(rows[0].Hits[0].AlreadyAssigned);
        Assert.NotNull(rows[1].Error); Assert.Empty(rows[1].Hits);
    }

    [Fact] public void ABallOrCornerRadiusCutterIsNotSwappedForASquareEndMill()
    {
        var ball=new AuditCutter("7","Ball D8","Mill.BallMill",8,30,null,"AxisS",7,"machineMagazine",Identity:"ball");
        var square=new AuditCutter("8","End mill D8","Mill.EndMill",8,30,null,"AxisS",8,"machineMagazine",Identity:"square");
        var milling=new OperationBrief(Operation:"slot",Width:10,Depth:5,NoInsideCorner:true);
        var review=ProjectToolAudit.Mill(milling,ball);
        Assert.Equal("unsupportedTool",review.Status);
        var op=new ProjectAuditRow("one","Slot","TST2DContouringOp",null,"7",ball,review,milling);
        var rows=ProjectToolPlan.Rows(new AuditReport(1,"test.stcp","metric",0,[op],[ball,square],[]),new Dictionary<string,ProjectPlanGeometry>());
        // the floor radius a ball or toroidal cutter leaves would be lost without a word
        Assert.Empty(rows[0].Hits);
        Assert.Contains("square end mill",rows[0].Error);
    }

    [Fact] public void AnOperationWithoutAToolUsesTheOnlyMagazineOrAsksWhichOne()
    {
        var drill=new AuditCutter("42","D10","Drill",10,48,118,"AxisS",2,"machineMagazine",Identity:"guid");
        var review=new GeometryReview("needsInput",["assignedTool"],[],[new(10,40,"through",false,2)]);
        var op=new ProjectAuditRow("one","Drill","HoleMachiningOp",null,null,null,review,Machine:"MX");
        var single=ProjectToolPlan.Rows(new AuditReport(1,"test.stcp","metric",0,[op],[drill],[]),new Dictionary<string,ProjectPlanGeometry>());
        Assert.Equal("42",Assert.Single(single[0].Hits).Key.ToolId);
        var turret=drill with {Id="43",Magazine="Turret",Identity="guid2"};
        var two=ProjectToolPlan.Rows(new AuditReport(1,"test.stcp","metric",0,[op],[drill,turret],[]),new Dictionary<string,ProjectPlanGeometry>());
        Assert.Contains("magazine",two[0].Questions);
        Assert.Empty(two[0].Hits);
    }

    /// <summary>The drill has to come out of the hole as well, and how far off the depth can be stays as it is.</summary>
    [Theory]
    [InlineData(40.9995,true)]
    [InlineData(40.998,false)]
    public void ThePlannedDrillReachesThroughTheHole(double reach,bool fits)
    {
        var drill=new AuditCutter("42","D10","Drill",10,reach,180,"",2,"projectToolList",Identity:"guid");
        var review=new GeometryReview("needsInput",["assignedTool"],[],[new(10,40,"through",false,2) {DepthSlackMm=0.001}]);
        var op=new ProjectAuditRow("one","Drill","HoleMachiningOp",null,null,null,review);
        var row=Assert.Single(ProjectToolPlan.Rows(new AuditReport(1,"test.stcp","metric",0,[op],[drill],[]),
            new Dictionary<string,ProjectPlanGeometry>{{"one",new("one",BreakthroughMm:1)}}));
        Assert.Equal(fits?[41d]:[],row.Hits.Select(h=>h.RequiredReachMm!.Value));
    }

    [Fact] public void AJobWithoutHolesIsPlannedWithTheSuppliedSizes()
    {
        var drill=new AuditCutter("42","D10","Drill",10,40,118,"",2,"projectToolList",Identity:"guid");
        var op=new ProjectAuditRow("one","Drill","HoleMachiningOp",null,null,null,ProjectToolAudit.Drill([],null));
        var rows=ProjectToolPlan.Rows(new AuditReport(1,"test.stcp","metric",0,[op],[drill,drill with {Id="43",ReachMm=39}],[]),
            new Dictionary<string,ProjectPlanGeometry>{{"one",new("one","tip",10,40)}});
        Assert.Equal("42",Assert.Single(rows[0].Hits).Key.ToolId);
    }

    [Fact] public async Task WithoutTheSpindleNoSavedAssemblyIsOfferedAndTheSpindleIsAsked()
    {
        var api=new FakeToolsApi { OperationAnswer=System.Text.Json.Nodes.JsonNode.Parse("""
            {"status":"ready","matches":{"items":[{"id":"c1","name":"Drill 10"}],"hasMore":false,"fits":{"c1":{"reachMm":50,"requiredMm":43,"reason":"fits",
             "assemblies":[{"libraryId":"L","assemblyId":"A","name":"BT40 holder","mountStatus":"unknown"}]}}}}
            """)!.AsObject() };
        var row=new PlanRow(new PlanStep("one",new OperationBrief(Operation:"drilling",Diameter:10,Depth:40,Bottom:"through"),"MX"));
        await SharedToolPlan.AddCatalogue([row],api,"token",1);
        // a saved assembly mounts on one spindle: with the spindle unknown its shank could be any
        Assert.DoesNotContain(row.Hits,h=>h.Key.Source=="warehouseAssembly");
        Assert.Contains(row.Hits,h=>h.Key.Source=="catalogue");
        Assert.Contains("spindle",row.Questions);
    }

    /// <summary>The site answers an insert ID it does not know with 404 and says so: one row, not the whole plan.</summary>
    [Fact] public async Task AnUnknownInsertFailsItsOwnRowAndTheRestOfThePlanGoesOn()
    {
        var api=new FakeToolsApi { OperationError=new ToolsHttpException(404,"{\"message\":\"Insert 0f1e is not in the catalogue.\"}") };
        var row=new PlanRow(new PlanStep("one",new OperationBrief(Operation:"turning",Side:"external",Hand:"right",Depth:2),"MX"));
        await SharedToolPlan.AddCatalogue([row],api,"token",1);
        Assert.Equal("Insert 0f1e is not in the catalogue.",row.Error);
        Assert.Empty(row.Hits);

        // the web server's page tells nothing
        api.OperationError=new ToolsHttpException(404,"<html><head><title>404 Not Found</title></head></html>");
        row=new PlanRow(row.Step);
        await SharedToolPlan.AddCatalogue([row],api,"token",1);
        Assert.Equal("tools.encycam.com answered 404",row.Error);
    }
}
