// Developer tool (0.7): build exr-linear-off-template.aep next to this script.
// The generic importer copies this item's interpretation ("Interpret As Linear
// Light: Off") onto exported EXR sequences, because that option is not scriptable.
// 1) In a new empty project run this script once. 2) Set the imported item to
// linear light Off by hand. 3) Run the script again: it checks the value and saves.
(function () {
    var NAME = "EXR线性光关-模板";
    var here = File($.fileName).parent;
    var image = File(here.fsName + "/exr-linear-off-template.exr");
    var output = File(here.fsName + "/exr-linear-off-template.aep");
    var p = app.project;
    var item = null;
    for (var i = 1; i <= p.numItems; i++) if (p.item(i).name === NAME) item = p.item(i);
    if (!item) {
        if (p.numItems !== 0) { alert("请在新建的空工程中运行。"); return; }
        if (!image.exists) { alert("找不到 " + image.fsName); return; }
        p.bitsPerChannel = 32;
        item = p.importFile(new ImportOptions(image));
        item.name = NAME;
        alert("第 1 步完成。\n请右键「" + NAME + "」› 解释素材 › 主要 › 颜色 › 线性光设为「关」› 确定，\n然后再运行一次本脚本。");
        return;
    }
    // The template image is a flat 0.2 grey. Linear light Off reads 0.2; On reads about 0.51.
    var probe = p.items.addComp("probe", item.width, item.height, 1, 1, 30);
    probe.layers.add(item);
    var holder = p.items.addComp("probe-holder", 10, 10, 1, 1, 30);
    var slider = holder.layers.addNull().property("ADBE Effect Parade").addProperty("ADBE Slider Control").property(1);
    slider.expression = 'var v = comp("probe").layer(1).sampleImage([' + item.width / 2 + ',' + item.height / 2 + '], [2, 2], true, 0); v[0] * 1000000;';
    var value = slider.valueAtTime(0, false) / 1000000;
    holder.remove();
    probe.remove();
    if (Math.abs(value - 0.2) > 0.01) {
        alert("读数为 " + value.toFixed(4) + "，线性光似乎仍未关闭（关闭时应为 0.2000）。请检查后再运行。");
        return;
    }
    p.save(output);
    alert("模板已保存：\n" + output.fsName + "\n读数 " + value.toFixed(4) + "（线性光：关）。");
})();
