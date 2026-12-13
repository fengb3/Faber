using System.Globalization;
using Faber.Sdk;

namespace Faber.Drivers.Bambu;

// Each entry pairs an operation with the reading for exactly that target.
// Inspection and preflight evaluate these same rules on their respective reports.
internal sealed class BambuControls(string? state)
{
    private static readonly string[] Sections = ["temperatures", "chamber", "fans", "lights", "motion"];
    private static readonly int[] ChamberTargets = [0, .. Enumerable.Range(40, 26)];
    private readonly List<Entry> entries = [];

    internal static string? Validate(BambuReports reports, PrinterControlRequest request)
    {
        var controls = reports.GetControls(Sections);
        if (controls is null)
            return "控制需要已识别的 X2D 和本次连接的完整状态报告。";
        if (controls.Find(request) is not { } entry)
            return "未找到对应的目标、属性或动作。请用 printer inspect 核对目标和操作名称。";

        var descriptor = entry.Descriptor;
        if (descriptor.Argument != request.Argument)
            return descriptor.Argument is null ? "设置属性不能附带动作参数。" : $"此动作需要参数 {descriptor.Argument}。";
        if (!descriptor.Available)
            return descriptor.Reason ?? "该操作当前不可用。";
        if (descriptor.Values is { } values)
        {
            string value = request.Operation == "invoke" && request.Value is "+1" or "+10"
                ? request.Value[1..] : request.Value;
            return values.Contains(value, StringComparer.Ordinal) ? null : $"允许值为 {string.Join("、", values)}。";
        }

        if (!int.TryParse(request.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int number)
            || number.ToString(CultureInfo.InvariantCulture) != request.Value
            || number < descriptor.Minimum || number > descriptor.Maximum || number % descriptor.Step != 0)
            return $"请输入 {descriptor.Minimum} 到 {descriptor.Maximum} 之间的整数，步长为 {descriptor.Step} {descriptor.Unit}。";
        return null;
    }

    internal static ControlReadback Readback(BambuReports reports, PrinterControlRequest request)
    {
        var actual = reports.GetControls(Sections)?.Find(request)?.Actual;
        return new(actual, actual is null ? null : actual == request.Value,
            reports.Latest?.ObservedAt.ToString("O", CultureInfo.InvariantCulture));
    }

    internal void Attach(SnapshotBuilder builder)
    {
        foreach (var target in entries.GroupBy(entry => entry.Target, StringComparer.Ordinal))
        {
            var descriptors = target.Select(entry => entry.Descriptor);
            builder.GetEntity(target.Key).Add(FaberComponents.Controls, new PrinterControls(
                descriptors.Where(item => item.Argument is null).ToArray(),
                descriptors.Where(item => item.Argument is not null).ToArray()));
        }
    }

    internal void AddTemperatures(BambuHardware hardware)
    {
        if (hardware.Bed is { } bed)
            AddTemperature("bed", bed, 120, hardware.BedRange, null);
        foreach (int id in hardware.MountedNozzles())
        {
            string target = $"nozzle-{id}";
            string? reason = hardware.NozzleUnavailable(id) ? "无法确认该挤出机已安装喷嘴。" : null;
            if (hardware.GetExtruderIndex(target) is null)
                reason ??= "无法确认喷嘴与挤出机的唯一对应关系。";
            AddTemperature(target, reason is null ? hardware.NozzleTemperature(id) : default, 300, hardware.NozzleRange, reason);
        }
    }

    internal void AddChamber(BambuAirduct airduct, BambuModel model, BambuHardware hardware, bool includeMode)
    {
        var capabilities = airduct.ChamberCapabilities(model);
        if (capabilities.SupportsChamber != true)
            return;

        var modes = airduct.ControlModes();
        string? modeReason = airduct.ChamberCoverage != "complete" || airduct.CurrentMode is not ("cooling" or "heating")
            ? "无法确认当前舱温模式和可选模式。" : null;
        if (includeMode && (modes.Length > 0 || airduct.CurrentMode is not null))
        {
            var reason = IdleReason("切换舱温模式") ?? modeReason;
            entries.Add(new("chamber", new("mode", "enum", reason is null, reason, Values: modes), airduct.CurrentMode));
        }

        if (hardware.Chamber is not { } reading || capabilities.SupportsChamberTemperatureEdit != true)
            return;

        // Below 40 °C the controller resets its target to zero. Higher targets
        // can implicitly change the air path, so require an explicit mode switch.
        string? locked = modeReason;
        if (airduct.CurrentMode == "cooling")
            locked = IdleReason("在强冷模式下调节目标舱温") ?? "请先将舱温模式切换到 heating，再设置目标舱温。";
        if (!reading.IsComplete)
            locked = "无法确认舱温读数。";

        var targets = ChamberTargets
            .Where(value => value >= hardware.ChamberRange?.Minimum && value <= hardware.ChamberRange?.Maximum)
            .Select(value => value.ToString(CultureInfo.InvariantCulture)).ToArray();
        if (targets.Length == 0)
            locked = "设备上报的舱温范围无效或没有可用档位。";
        entries.Add(new("chamber", new("targetCelsius", "integer", locked is null, locked, "°C",
            Values: targets, Description: "可选值中，0 关闭控温，其他值设置加热目标。"), FormatTarget(reading)));
    }

    internal void AddFans(BambuAirduct airduct, BambuModel model)
    {
        foreach (var (target, fan) in airduct.ReadFans(model))
        {
            if (fan.PartId is not (1 or 2 or 3 or 10))
                continue;

            string? reason = fan.ManualControl switch
            {
                false => "当前模式下此风扇由设备管理，不能手动调速。",
                true when airduct.HasValidParts && fan.SpeedPercent.HasValue && airduct.ChamberCoverage == "complete"
                    && airduct.CurrentMode is "cooling" or "heating" => null,
                _ => "无法确认风扇档位或当前模式下的手调权限。",
            };
            var range = airduct.FanRange(fan.PartId);
            if (range is null)
                reason ??= "设备上报的风扇调速范围无效。";
            entries.Add(new(target, new("speedPercent", "integer", reason is null, reason, "%", range?.Minimum, range?.Maximum, 10),
                airduct.HasValidParts ? fan.SpeedPercent?.ToString(CultureInfo.InvariantCulture) : null));
        }
    }

    internal void AddLights(BambuLights lights)
    {
        foreach (var (node, mode) in lights.Modes)
        {
            if (node is not ("chamber_light" or "chamber_light2"))
                continue;
            string? actual = mode is "on" or "off" or "flashing" ? mode : null;
            string? reason = actual is null || lights.Coverage != "complete" ? "无法确认当前灯光状态。" : null;
            entries.Add(new("lights/" + node, new("mode", "enum", reason is null, reason, Values: ["off", "on"]), actual));
        }
    }

    internal void AddMotion(BambuMotion motion, bool supportsAxisControl)
    {
        AddAxis("motion/x", motion.Homed(1), "正值使打印头向右，负值向左。");
        AddAxis("motion/y", motion.Homed(2), "正值使打印头向后，负值向前。");
        AddAxis("motion/z", motion.Homed(4), "正值使热床下降，负值上升。");

        void AddAxis(string target, bool? homed, string direction)
        {
            string? reason = IdleReason("点动");
            if (!supportsAxisControl)
                reason ??= "设备未声明支持 xyz_ctrl 点动。";
            if (homed != true)
                reason ??= "无法确认所选轴已归零。";
            entries.Add(new(target, new("jog", "integer", reason is null, reason, "mm",
                Values: ["-10", "-1", "1", "10"], Argument: "deltaMm",
                Description: direction + "剩余行程未知，请在机旁确认方向和距离。"), null));
        }
    }

    private Entry? Find(PrinterControlRequest request) =>
        entries.SingleOrDefault(entry => entry.Target == request.Target && entry.Descriptor.Name == request.Name
            && request.Operation == (entry.Descriptor.Argument is null ? "set" : "invoke"));

    private void AddTemperature(string target, BambuTemperature reading, int maximum,
        (int Minimum, int Maximum)? range, string? reason)
    {
        if (!reading.IsComplete)
            reason ??= "无法确认当前温度读数。";
        range = range is { } limits && limits.Minimum <= maximum
            ? (limits.Minimum, Math.Min(limits.Maximum, maximum)) : null;
        if (range is null)
            reason ??= "设备上报的温度范围无效或与机型限制不符。";
        entries.Add(new(target, new("targetCelsius", "integer", reason is null, reason, "°C",
            range?.Minimum, range?.Maximum, 1), FormatTarget(reading)));
    }

    private static string? FormatTarget(BambuTemperature reading) =>
        reading.TargetCelsius?.ToString(CultureInfo.InvariantCulture);

    private string? IdleReason(string operation) => state switch
    {
        "IDLE" or "FINISH" => null,
        "RUNNING" or "PAUSE" or "PREPARE" => $"打印任务进行中，不能{operation}。",
        _ => $"无法确认空闲，不能{operation}。",
    };

    private sealed record Entry(string Target, ControlDescriptor Descriptor, string? Actual);
}
