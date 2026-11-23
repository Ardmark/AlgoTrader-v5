namespace AlgoTrader.Backtest.Migrations
{
    using System;
    using System.Data.Entity.Migrations;
    
    public partial class ChartLineAlert : DbMigration
    {
        public override void Up()
        {
            AddColumn("dbo._ChartLines", "AlertEnabled", c => c.Boolean(nullable: false));
        }
        
        public override void Down()
        {
            DropColumn("dbo._ChartLines", "AlertEnabled");
        }
    }
}
