namespace Game.Tool;
internal sealed class ImageInventoryDialog : AssetManagerDialog
{
    public ImageInventoryDialog(string gameData) : base(gameData, imagesOnly:true) { }
}
