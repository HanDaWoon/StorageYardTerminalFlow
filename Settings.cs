using System.Collections.Generic;
using Colossal;
using Colossal.IO.AssetDatabase;
using Game.Modding;
using Game.Settings;

namespace StorageYardTerminalFlow
{
    [FileLocation(nameof(StorageYardTerminalFlow))]
    public sealed class Settings : ModSetting
    {
        public bool Optimize { get; set; }
        [SettingsUIDisableByCondition(typeof(Settings), nameof(IsMultiTruckDisabled))]
        public bool MultiTruck { get; set; }
        [SettingsUIDisableByCondition(typeof(Settings), nameof(IsCollisionOptionDisabled))]
        public bool IgnoreInternalCollisions { get; set; }
        public bool Measure { get; set; }
        public Settings(IMod mod) : base(mod) { SetDefaults(); }
        public bool IsMultiTruckDisabled() => !Optimize;
        public bool IsCollisionOptionDisabled() => IsMultiTruckDisabled() || !MultiTruck;
        public override void SetDefaults()
        {
            Optimize = true;
            MultiTruck = true;
            IgnoreInternalCollisions = false;
            Measure = false;
        }
    }

    internal sealed class Locale : IDictionarySource
    {
        private readonly Settings s;
        private readonly bool ko;
        public Locale(Settings settings, bool korean) { s = settings; ko = korean; }
        public IEnumerable<KeyValuePair<string, string>> ReadEntries(IList<IDictionaryEntryError> errors,
            Dictionary<string, int> indexCounts)
        {
            return new Dictionary<string, string>
            {
                [s.GetSettingsLocaleID()] = "Storage Yard & Terminal Flow",
                [s.GetOptionTabLocaleID("General")] = ko ? "일반" : "General",
                [s.GetOptionLabelLocaleID(nameof(Settings.Optimize))] = ko ? "저장고와 화물역 내부 정체 완화" : "Smooth truck arrivals",
                [s.GetOptionDescLocaleID(nameof(Settings.Optimize))] = ko
                    ? "저장고, 화물 열차 터미널, 화물 운반역 안에서 하역 지점에 접근한 저속 트럭의 도착을 조금 일찍 인식합니다. 화물 처리는 게임이 담당합니다."
                    : "Recognize slow trucks reaching their assigned loading point inside Storage Yards, Cargo Train Terminals and Cargo Transfer Stations. The game handles the cargo.",
                [s.GetOptionLabelLocaleID(nameof(Settings.MultiTruck))] = ko ? "하역 구역에서 여러 대 동시 처리" : "Serve multiple trucks in the loading area",
                [s.GetOptionDescLocaleID(nameof(Settings.MultiTruck))] = ko
                    ? "정체 완화를 켜면 사용할 수 있습니다. 차체와 트레일러 사이에 여유가 있는 트럭들이 같은 시설에서 함께 상하차합니다. 끄면 각 트럭이 따로 하역합니다."
                    : "Requires smooth arrivals. Coordinate nearby arrivals at the same facility after checking cab and trailer clearance. Turn off for individual loading.",
                [s.GetOptionLabelLocaleID(nameof(Settings.IgnoreInternalCollisions))] = ko ? "시설 내부 화물차 간 충돌 무시" : "Ignore truck collisions inside facilities",
                [s.GetOptionDescLocaleID(nameof(Settings.IgnoreInternalCollisions))] = ko
                    ? "정체 완화와 동시 처리를 모두 켜면 사용할 수 있습니다. 구내에서 움직이는 화물차를 지날 때 차체가 겹쳐 보일 수 있습니다. 멈춘 앞차에 대한 제동과 하역 시 안전 간격, 출입구 합류 규칙은 유지합니다."
                    : "Requires smooth arrivals and multi-truck loading. Trucks can overlap while passing a moving truck inside the facility. Braking for stopped trucks, loading clearance and gate merging rules still apply.",
                [s.GetOptionLabelLocaleID(nameof(Settings.Measure))] = ko ? "처리량과 저속 차량 수 기록" : "Record throughput and queues",
                [s.GetOptionDescLocaleID(nameof(Settings.Measure))] = ko ? "비교용 CSV 파일을 ModsData 폴더에 기록합니다. 정체 완화 기능을 꺼도 작동합니다. 평소에는 끄는 것이 좋습니다." : "Write diagnostic CSV files under ModsData, even when optimization is off. Leave off for normal play."
            };
        }

        public void Unload() { }
    }
}
