// Сборка ds-logo.psd из PNG-слоёв (C:\cft\dslogo\L-*.png), снизу вверх
app.displayDialogs = DialogModes.NO;
app.preferences.rulerUnits = Units.PIXELS;
var dir = "C:/cft/dslogo/";
var names = ["bg", "D", "plank", "S", "rim"];
var doc = app.documents.add(512, 512, 72, "ds-logo", NewDocumentMode.RGB, DocumentFill.TRANSPARENT);
var base = doc.activeLayer;
for (var i = 0; i < names.length; i++) {
  var src = app.open(new File(dir + "L-" + names[i] + ".png"));
  var l = src.activeLayer.duplicate(doc, ElementPlacement.PLACEATBEGINNING);
  src.close(SaveOptions.DONOTSAVECHANGES);
  app.activeDocument = doc;
  l.name = names[i];
}
base.remove();
var o = new PhotoshopSaveOptions(); o.layers = true;
doc.saveAs(new File(dir + "ds-logo.psd"), o, true);
var png = new PNGSaveOptions(); doc.saveAs(new File(dir + "ds-logo-ps.png"), png, true);
var r = []; for (var k = 0; k < doc.layers.length; k++) r.push(doc.layers[k].name);
var f = new File(dir + "result.txt"); f.open("w"); f.write("layers: " + r.join(",")); f.close();
doc.close(SaveOptions.DONOTSAVECHANGES);
