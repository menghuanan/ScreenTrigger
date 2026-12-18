using ScreenTrigger.User;

internal static class VariableCases
{
    internal static object Write(string output)
    {
        static VariableStep Step(string name, string operation, string input, string right = "",
            string field = "", string kind = "数值", string other = "数值", bool assign = false) =>
            new VariableStep(name, name, operation, input, field, right, other, assign) { Data = new(kind) };

        static void Reject(VariableStep step)
        {
            try { step.Source(); }
            catch (FormatException) { return; }
            throw new Exception("未拒绝非法步骤 " + step.Operation);
        }
        Reject(Step("bad","加","1); click() --","1"));
        Reject(Step("bad","除","1","0"));
        Reject(Step("bad","乘","NaN","2"));
        Reject(Step("bad","分割","abc",kind:"文本"));
        Reject(Step("bad","索引","items","0",kind:"引用字段"));
        var pixel = Step("x","加","-240","17") with { Data = new("数值", LeftUnit:"screen_physical") };
        Reject(pixel with { Input = "1.5" });
        Reject(pixel with { Data = pixel.Data! with { RightUnit = "image_pixel" } });

        var rows = new List<string>();
        void Add(VariableStep s)
        {
            string line = s.Source();
            if (VariableStep.Read(line) != s || VariableStep.Read(line + " + 1") != null)
                throw new Exception("标记未还原或误认手写代码 " + s.Operation);
            rows.Add(line);
        }
        Add(pixel);
        Add(Step("delta","减","x","7",kind:"引用字段") with { Data = new("引用字段",LeftUnit:"screen_physical") });
        Add(Step("product","乘","2","3"));
        Add(Step("quotient","除","product","4",kind:"引用字段") with { Data = new("引用字段","向上") });
        Add(Step("literal","字面替换","中.🙂%.",".","%1",kind:"文本"));
        Add(Step("pieces","分割","a..中.",".",kind:"文本"));
        Add(Step("part","截取","中🙂%","2","1",kind:"文本"));
        Add(Step("past","截取","中🙂%","9","1",kind:"文本"));
        Add(Step("trimmed","首尾去空格"," \t 中🙂 \n",kind:"文本"));
        Add(Step("order","首个匹配","订单 AB-123，金额 45.60",@"([A-Z]+-\d+)","1",kind:"文本"));
        Add(Step("amount","全部匹配","订单 AB-123，金额 45.60",@"\d+\.\d+","0",kind:"文本"));
        Add(Step("runs","增加","1") with { Data = new("数值",Global:true,Counter:"runs") });
        Add(new VariableStep("failed","失败","小于","runs",Right:"3"));
        Add(Step("failures","条件累加","1",field:"failed") with { Data = new("数值",Global:true,Counter:"failures") });
        Add(Step("c","初始化","4"));
        Add(Step("c","减少","1",assign:true));
        Add(Step("items","新建列表","",kind:"空数组"));
        foreach (var value in new[] { "甲", "", "乙" })
            Add(Step("items","追加","items",value,kind:"引用字段",other:value == "" ? "空值" : "文本",assign:true));
        Add(Step("rest","删除","items","1",kind:"引用字段"));
        Add(Step("second","索引","rest","2",kind:"引用字段"));
        Add(Step("count","长度","rest",kind:"引用字段"));
        Add(Step("empty","删除","rest","1",kind:"引用字段"));
        Add(Step("empty","删除","empty","1",kind:"引用字段",assign:true));
        rows.Add("local hits = {matches={{text='甲'},{text='乙'},{text='丙'}}}");
        Add(Step("seen","新建列表","",kind:"空数组"));
        rows.Add(new FlowStep { Kind=FlowKind.For, Id="visits", LoopId="visits", CountMode="list",
            CountVar="hits.matches", IndexVar="i", ResultVar="hit" }.Source());
        Add(Step("seen","追加","seen","hit.text",kind:"引用字段",other:"引用字段",assign:true));
        rows.Add("end");
        rows.Add("return {x,delta,product,quotient,literal,pieces,part,past,trimmed,order,amount,runs,failures,c,items,rest,second,count,empty,seen}");
        var source = string.Join("\n", rows);
        var restored = ScriptAssembly.Read(source, out string tail);
        FlowValidator.ValidateAll(restored);
        if (ScriptAssembly.Write(restored,tail) != source || restored.Count(r => r.Variable != null) != rows.Count - 4
            || restored.Count(r => r.Flow?.CountMode == "list") != 1)
            throw new Exception("变量或遍历步骤往返丢失");
        File.WriteAllText(Path.Combine(output, "variables.lua"), source);

        var invalid = new[] {
            Step("bad","除","1","zero",other:"引用字段"),
            Step("bad","加","inf","1",kind:"引用字段"),
            Step("bad","索引","items","4",kind:"引用字段"),
            Step("bad","加","hit.center.x","2") with { Data=new("引用字段",LeftUnit:"screen_physical") }
        };
        for (int i=0; i<invalid.Length; i++)
            File.WriteAllText(Path.Combine(output, $"reject-{i}.lua"),
                "local zero,inf,items,hit=0,math.huge,{1},{center={x=10},space='image_pixel'}\n" +
                invalid[i].Source() + "\nclick()");
        return new { steps = restored.Count, negative = invalid.Length };
    }
}
